using LyftaToSheets.Lyfta;
using LyftaToSheets.Models;
using LyftaToSheets.Sync;

namespace LyftaToSheets.Services;

/// <summary>Cruza os treinos do Lyfta com a folha do coach e produz propostas de importação.
///
/// A filtragem de "o que ainda falta sincronizar" é feita pelo <see cref="SyncPlanner"/> (identidade
/// do workout via <see cref="ISyncStateStore"/>, agrupado por dia de calendário) — não há aqui nenhuma
/// heurística de "já está gravado" por comparação de texto nem de "semana ISO mais recente".</summary>
public sealed class ImportService
{
    private readonly ILyftaClient _lyfta;
    private readonly MesocicloService _mesociclo;
    private readonly ISyncStateStore _syncState;
    private readonly ILogger<ImportService> _log;

    public ImportService(ILyftaClient lyfta, MesocicloService mesociclo, ISyncStateStore syncState, ILogger<ImportService> log)
    {
        _lyfta = lyfta;
        _mesociclo = mesociclo;
        _syncState = syncState;
        _log = log;
    }

    /// <summary>Gera as propostas de sincronização: para cada treino (A/B/C/D), TODOS os workouts do
    /// Lyfta ainda por sincronizar, por ordem cronológica, colocados em semanas livres consecutivas da
    /// folha (a partir da próxima semana livre), com mapeamento por posição.
    ///
    /// "Já sincronizado" = tudo até ao workout escrito na última semana preenchida da folha (ver
    /// <see cref="IdentificarAncora"/>). A folha tem sempre a última palavra: se o utilizador apagar uma
    /// semana à mão, o treino volta a ser proposto; se outra instância da app (IIS vs. local) já a
    /// escreveu, não é escrito outra vez.</summary>
    public async Task<IReadOnlyList<TreinoPreview>> GerarPreviewAsync(CancellationToken ct = default)
    {
        _log.LogInformation("Import: a gerar preview...");
        var workouts = await _lyfta.GetWorkoutsAsync(ct);
        var historico = await _syncState.CarregarAsync(ct);
        var treinosFolha = await _mesociclo.LerParaImportacaoAsync(ct);

        var previews = new List<TreinoPreview>();
        foreach (var tf in treinosFolha)
        {
            var porDia = SyncPlanner.PorDiaDeTreino(workouts, tf.Nome);
            var (ancora, ancoraIdentificada) = IdentificarAncora(tf, porDia, workouts, historico);
            var lista = SyncPlanner.EscolherPendentes(porDia, ancora);
            if (lista.Count == 0)
            {
                _log.LogInformation("Import: {Treino} — sem workout novo para este treino, ignorado.", tf.Nome);
                continue;
            }

            int semana = tf.ProximaSemana;
            foreach (var w in lista)
            {
                var (linhas, avisos) = MapearPosicional(tf.Exercicios, w.Exercises);
                if (!ancoraIdentificada)
                    avisos.Add($"Não consegui identificar que treino do Lyfta está na semana {tf.ProximaSemana - 1} da folha " +
                               "(preenchida à mão ou editada?). Confirma que este treino ainda não está escrito antes de gravar.");

                _log.LogInformation("Import: {Treino} — proposta para a semana {Semana} ({Linhas} linhas, treino de {Data}).",
                    tf.Nome, semana, linhas.Count, w.WorkoutPerformDate);

                previews.Add(new TreinoPreview
                {
                    Nome = tf.Nome,
                    Semana = semana,
                    DataLyfta = w.WorkoutPerformDate,
                    LyftaWorkoutId = w.Id,
                    Linhas = linhas,
                    Avisos = avisos
                });
                semana++;
            }
        }

        // Por semana primeiro (a ordem em que o utilizador fez os treinos), e dentro da semana pela
        // ordem dos blocos na folha — OrderBy é estável.
        previews = previews.OrderBy(p => p.Semana).ToList();
        _log.LogInformation("Import: {Count} propostas geradas.", previews.Count);
        return previews;
    }

    /// <summary>Descobre que workout do Lyfta está escrito na ÚLTIMA semana preenchida deste treino — é
    /// a âncora a partir da qual tudo o que vem depois está por sincronizar. Só olha para essa semana
    /// (nunca para semanas antigas: uma correspondência antiga levaria a re-propor o histórico todo).
    ///  1) o estado local, se tiver registo dessa semana e a célula ainda tiver dados;
    ///  2) senão, o conteúdo da folha (apanha o que outra instância da app, ou o utilizador, escreveu).
    /// Devolve <c>identificada = false</c> se a semana tem dados mas nenhum workout lhes corresponde —
    /// nesse caso só se propõe o mais recente, com aviso.
    ///
    /// Semanas repetidas: se a última semana resolve para o MESMO workout que a(s) semana(s) anterior(es)
    /// — semana copiada à mão da anterior, ou duas sessões com conteúdo idêntico — cada semana
    /// preenchida "gasta" um workout, por isso a âncora avança um dia de treino por cada repetição.
    /// Caso real: semana 34 de C/D copiada à mão da 33; os treinos de 06/11 e 07/11 já estavam
    /// "representados" pela 34 e eram propostos (mal) para a 35.</summary>
    private (LyftaWorkout? ancora, bool identificada) IdentificarAncora(
        TreinoImport tf, IReadOnlyList<LyftaWorkout> porDia, IReadOnlyList<LyftaWorkout> todos,
        IReadOnlyDictionary<string, TreinoSyncState> historico)
    {
        int ultimaSemana = tf.ProximaSemana - 1;
        if (!tf.ValoresPorSemana.ContainsKey(ultimaSemana))
            return (null, true); // folha vazia para este treino — não há nada a identificar

        var ancora = WorkoutDaSemana(tf, ultimaSemana, porDia, todos, historico);
        if (ancora is null)
        {
            _log.LogWarning("Import: {Treino} — não consegui identificar que workout está na semana {Semana}; só o mais recente será proposto.",
                tf.Nome, ultimaSemana);
            return (null, false);
        }

        int repeticoes = 0;
        for (int s = ultimaSemana - 1; s >= 1 && tf.ValoresPorSemana.ContainsKey(s); s--)
        {
            var anterior = WorkoutDaSemana(tf, s, porDia, todos, historico);
            if (anterior is null || !MesmoDia(anterior, ancora)) break;
            repeticoes++;
        }
        if (repeticoes == 0) return (ancora, true);

        int idx = -1;
        for (int i = 0; i < porDia.Count; i++)
            if (MesmoDia(porDia[i], ancora)) { idx = i; break; }
        if (idx < 0) return (ancora, true);

        var avancada = porDia[Math.Min(idx + repeticoes, porDia.Count - 1)];
        _log.LogInformation("Import: {Treino} — semana {Semana} repete o workout de {Data} ({N} semanas iguais); conta como o treino de {Avancada}.",
            tf.Nome, ultimaSemana, ancora.WorkoutPerformDate, repeticoes + 1, avancada.WorkoutPerformDate);
        return (avancada, true);
    }

    /// <summary>Que workout está escrito numa semana preenchida da folha: estado local primeiro (se a
    /// célula ainda tiver dados), depois o conteúdo. Null se nenhum corresponde.</summary>
    private LyftaWorkout? WorkoutDaSemana(
        TreinoImport tf, int semana, IReadOnlyList<LyftaWorkout> porDia, IReadOnlyList<LyftaWorkout> todos,
        IReadOnlyDictionary<string, TreinoSyncState> historico)
    {
        if (!tf.ValoresPorSemana.TryGetValue(semana, out var valores)) return null;

        if (historico.TryGetValue(TreinoSyncState.Chave(tf.Nome, semana), out var registo))
        {
            // Procura em todos (não só em porDia, que guarda um lançamento por dia): a âncora só conta pelo dia.
            var porEstado = todos.FirstOrDefault(w => w.Id == registo.UltimoWorkoutId);
            if (porEstado is not null) return porEstado;
        }

        var porConteudo = SyncPlanner.IdentificarWorkoutDaSemana(porDia, w =>
        {
            var (linhas, _) = MapearPosicional(tf.Exercicios, w.Exercises);
            var comValor = linhas.Where(l => !string.IsNullOrWhiteSpace(l.Valor)).ToList();
            int iguais = comValor.Count(l => valores.TryGetValue(l.Linha, out var v) && v == l.Valor.Trim());
            return (iguais, comValor.Count);
        });
        if (porConteudo is not null)
            _log.LogInformation("Import: {Treino} — semana {Semana} identificada pelo conteúdo da folha (treino de {Data}).",
                tf.Nome, semana, porConteudo.WorkoutPerformDate);
        return porConteudo;
    }

    private static bool MesmoDia(LyftaWorkout a, LyftaWorkout b)
    {
        if (a.Id == b.Id) return true;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return DateTime.TryParse(a.WorkoutPerformDate, ci, System.Globalization.DateTimeStyles.None, out var da)
            && DateTime.TryParse(b.WorkoutPerformDate, ci, System.Globalization.DateTimeStyles.None, out var db)
            && da.Date == db.Date;
    }

    /// <summary>Grava uma proposta na folha (uma semana de um treino) e, SÓ DEPOIS de a escrita ter
    /// sucesso, regista o estado de sincronização — é o que faz o mecanismo de dedupe funcionar; sem
    /// isto a app voltaria a propor o mesmo treino para sempre. Se a escrita falhar, a exceção propaga
    /// e nada é registado.</summary>
    public async Task GravarAsync(TreinoPreview preview, CancellationToken ct = default)
    {
        _log.LogInformation("Import: a gravar {Treino} na semana {Semana}...", preview.Nome, preview.Semana);
        await _mesociclo.GravarLoteAsync(
            preview.Semana,
            preview.Linhas.Where(l => !string.IsNullOrWhiteSpace(l.Valor)).Select(l => (l.Linha, l.Valor)),
            ct);

        await _syncState.RegistarAsync(preview.Nome, preview.LyftaWorkoutId, preview.DataLyfta, preview.Semana, ct);
    }

    /// <summary>Gera a proposta para REENVIAR um treino para uma semana já escrita (a partir da "visão
    /// geral"). Ao contrário do sync normal, não filtra por já-sincronizado — um pedido de reenvio é
    /// sempre para reescrever — mas tenta o máximo possível descobrir o workout CERTO:
    ///
    /// 1) Se esta app já escreveu essa semana (está no histórico de <see cref="ISyncStateStore"/>),
    ///    usa a identidade exata desse workout — nunca desalinha, mesmo que a folha tenha semanas sem
    ///    workout correspondente direto no Lyfta (semanas puladas, preenchidas à mão, etc.).
    /// 2) Caso contrário (semana escrita antes de este histórico existir, ou nunca sincronizada por
    ///    esta app), recorre ao melhor esforço de sempre: a semana N corresponde ao N-ésimo dia de
    ///    calendário em que esse treino foi feito no Lyfta.</summary>
    public async Task<TreinoPreview?> GerarPreviewParaSemanaAsync(string nomeTreino, int semana, CancellationToken ct = default)
    {
        _log.LogInformation("Import: a gerar proposta para reenviar {Treino} (semana {Semana})...", nomeTreino, semana);

        var tf = await _mesociclo.LerTreinoAsync(nomeTreino, semana, ct);
        if (tf is null)
        {
            _log.LogWarning("Import: {Treino} não existe na folha.", nomeTreino);
            return null;
        }

        var workouts = await _lyfta.GetWorkoutsAsync(ct);

        LyftaWorkout? w = null;
        var historico = await _syncState.CarregarAsync(ct);
        if (historico.TryGetValue(TreinoSyncState.Chave(nomeTreino, semana), out var registo))
        {
            w = workouts.FirstOrDefault(x => x.Id == registo.UltimoWorkoutId);
            if (w is not null)
                _log.LogInformation("Import: {Treino} semana {Semana} — workout identificado pelo histórico (id {Id}).", nomeTreino, semana, w.Id);
        }

        if (w is null)
        {
            var porDia = SyncPlanner.PorDiaDeTreino(workouts, nomeTreino);
            if (semana >= 1 && semana <= porDia.Count)
                w = porDia[semana - 1];
        }

        if (w is null)
        {
            _log.LogWarning("Import: sem workout do Lyfta correspondente à semana {Semana} de {Treino}.", semana, nomeTreino);
            return null;
        }

        var (linhas, avisos) = MapearPosicional(tf.Exercicios, w.Exercises);

        return new TreinoPreview
        {
            Nome = tf.Nome,
            Semana = semana,
            DataLyfta = w.WorkoutPerformDate,
            LyftaWorkoutId = w.Id,
            Linhas = linhas,
            Avisos = avisos
        };
    }

    /// <summary>Mapeia os exercícios da folha com os exercícios do Lyfta POSICIONALMENTE (mesmo índice),
    /// até ao menor dos dois tamanhos; avisa se os totais diferirem — partilhado entre o fluxo de
    /// sincronização normal e o de reenvio manual.</summary>
    private static (List<LinhaPreview> linhas, List<string> avisos) MapearPosicional(
        IReadOnlyList<Exercicio> exerciciosFolha, List<LyftaExercise>? exerciciosLyfta)
    {
        var exLyfta = exerciciosLyfta ?? new List<LyftaExercise>();
        var avisos = new List<string>();
        if (exLyfta.Count != exerciciosFolha.Count)
            avisos.Add($"A folha tem {exerciciosFolha.Count} exercícios e o Lyfta tem {exLyfta.Count}. " +
                       "Confirma o alinhamento por posição antes de gravar.");

        var linhas = new List<LinhaPreview>();
        int n = Math.Min(exLyfta.Count, exerciciosFolha.Count);
        for (int i = 0; i < n; i++)
        {
            var alvo = exerciciosFolha[i];
            var origem = exLyfta[i];
            linhas.Add(new LinhaPreview
            {
                Linha = alvo.Linha,
                ExercicioFolha = alvo.Nome,
                ExercicioLyfta = origem.ExerciseName,
                Valor = WorkoutFormatter.FormatarSets(origem.Sets ?? new List<LyftaSet>())
            });
        }
        return (linhas, avisos);
    }
}
