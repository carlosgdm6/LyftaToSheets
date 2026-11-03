using System.Globalization;
using LyftaToSheets.Lyfta;
using LyftaToSheets.Services;

namespace LyftaToSheets.Sync;

/// <summary>Decide QUAIS workouts do Lyfta ainda não foram sincronizados, e a que posição cronológica
/// (dia de treino) corresponde um workout já sincronizado. Lógica pura, sem I/O — por isso totalmente
/// testável sem Google Sheets nem Lyfta reais.
///
/// Substitui duas heurísticas frágeis da versão anterior:
///  1) "semana ISO mais recente entre todos os treinos" — partia (e às vezes ignorava treinos
///     inteiros) sempre que os treinos de uma mesma semana de treino caíam em semanas de calendário
///     ISO diferentes (ex: TREINO A à quinta, TREINO D no domingo seguinte).
///  2) "já está gravado" por comparação de texto com a semana anterior da folha — dava falso
///     positivo sempre que repetias o mesmo peso/reps em duas semanas seguidas, e por isso saltava
///     a escrita de um treino que ainda não tinha sido escrito.
/// Esta versão usa a IDENTIDADE do workout (Id do Lyfta), guardada em <see cref="ISyncStateStore"/>,
/// e agrupa por DIA DE CALENDÁRIO em vez de semana ISO (nunca corta ao meio uma semana de treino).</summary>
public static class SyncPlanner
{
    /// <summary>Workouts de UM treino (por dia, cronológicos — ver <see cref="PorDiaDeTreino"/>) ainda
    /// por sincronizar: TODOS os de dias posteriores à <paramref name="ancora"/> (o workout que está
    /// escrito na última semana preenchida da folha). Sem âncora conhecida devolve só o mais recente —
    /// nunca despeja o histórico inteiro do Lyfta na folha.
    ///
    /// Bug histórico: o planner devolvia sempre SÓ o workout mais recente de cada treino. Bastava
    /// passar uma semana sem sincronizar (ex: o token do Google expirou no IIS a 28/10) para o treino
    /// intermédio ser saltado em silêncio e nunca mais aparecer.</summary>
    public static IReadOnlyList<LyftaWorkout> EscolherPendentes(IReadOnlyList<LyftaWorkout> workoutsPorDia, LyftaWorkout? ancora)
    {
        if (workoutsPorDia.Count == 0) return [];
        if (ancora is null) return [workoutsPorDia[^1]];

        // Por dia (não por Id): se num dia houve dois lançamentos, esse dia conta como sincronizado.
        var diaAncora = ParseData(ancora.WorkoutPerformDate)?.Date;
        if (diaAncora is null) return [workoutsPorDia[^1]];
        return workoutsPorDia.Where(w => ParseData(w.WorkoutPerformDate)!.Value.Date > diaAncora.Value).ToList();
    }

    /// <summary>Qual destes workouts está escrito numa semana da folha, pelo conteúdo: o que tem mais
    /// linhas iguais, desde que sejam mais de metade (tolera uma ou outra célula corrigida à mão).
    /// Em empate (duas sessões iguais) fica o mais antigo — o pior caso é voltar a propor o mais
    /// recente, que se vê na pré-visualização, em vez de o perder em silêncio. Null se nenhum serve.
    ///
    /// Existe porque a memória local (<see cref="ISyncStateStore"/>) é por instância: a app corre no
    /// IIS e localmente, cada uma com o seu sync_state.json, e a que não escreveu uma semana achava que
    /// o treino ainda estava por sincronizar — e escrevia-o outra vez na semana seguinte (duplicado).
    /// A folha é partilhada, por isso é ela a fonte de verdade final.</summary>
    public static LyftaWorkout? IdentificarWorkoutDaSemana(
        IReadOnlyList<LyftaWorkout> workoutsPorDia,
        Func<LyftaWorkout, (int iguais, int total)> comparar)
    {
        LyftaWorkout? melhor = null;
        int melhorIguais = 0;
        foreach (var w in workoutsPorDia)
        {
            var (iguais, total) = comparar(w);
            if (iguais * 2 <= total || iguais <= melhorIguais) continue;
            melhor = w;
            melhorIguais = iguais;
        }
        return melhor;
    }

    /// <summary>Workouts de um treino agrupados por dia de calendário (um workout por dia — o mais
    /// recente desse dia, caso haja mais do que um lançamento), ordenados cronologicamente. A posição
    /// N (1-based) nesta lista corresponde à semana N da folha — usado para reenviar uma semana já
    /// escrita a partir da "Visão geral".</summary>
    public static IReadOnlyList<LyftaWorkout> PorDiaDeTreino(IReadOnlyList<LyftaWorkout> workouts, string treino)
    {
        return ComDataValida(workouts)
            .Where(x => x.treino == treino)
            .GroupBy(x => x.data.Date)
            .OrderBy(g => g.Key)
            .Select(g => g.OrderByDescending(x => x.data).First().w)
            .ToList();
    }

    private static List<(string treino, DateTime data, LyftaWorkout w)> ComDataValida(IReadOnlyList<LyftaWorkout> workouts)
        => workouts
            .Select(w => (treino: WorkoutFormatter.NormalizarTreino(w.Title), data: ParseData(w.WorkoutPerformDate), w))
            .Where(x => x.treino is not null && x.data is not null)
            .Select(x => (x.treino!, x.data!.Value, x.w))
            .ToList();

    private static DateTime? ParseData(string s)
        => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
