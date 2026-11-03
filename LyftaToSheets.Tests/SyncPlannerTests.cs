using System.Globalization;
using LyftaToSheets.Lyfta;
using LyftaToSheets.Sync;

namespace LyftaToSheets.Tests;

public class SyncPlannerTests
{
    private static LyftaWorkout Workout(long id, string titulo, string data)
        => new() { Id = id, Title = titulo, WorkoutPerformDate = data };

    private static IReadOnlyList<long> Ids(IEnumerable<LyftaWorkout> workouts) => workouts.Select(w => w.Id).ToList();

    // ---------------------------------------------------------------- EscolherPendentes

    [Fact]
    public void EscolherPendentes_SemAncora_DevolveSoOMaisRecenteENuncaOHistoricoInteiro()
    {
        // Primeira utilização, ou folha vazia/não identificada: não se pode despejar meses de
        // histórico do Lyfta na folha — só o mais recente.
        var porDia = new[]
        {
            Workout(1, "TREINO A", "2025-01-02"),
            Workout(2, "TREINO A", "2025-01-09"),
            Workout(3, "TREINO A", "2025-01-16"),
        };

        var pendentes = SyncPlanner.EscolherPendentes(porDia, ancora: null);

        Assert.Equal(new long[] { 3 }, Ids(pendentes));
    }

    [Fact]
    public void EscolherPendentes_SemWorkouts_DevolveVazio()
    {
        Assert.Empty(SyncPlanner.EscolherPendentes(Array.Empty<LyftaWorkout>(), ancora: null));
        Assert.Empty(SyncPlanner.EscolherPendentes(Array.Empty<LyftaWorkout>(), Workout(1, "TREINO A", "2025-01-02")));
    }

    /// <summary>Bug real (cenário 1): passou uma semana sem sincronizar e entretanto houve dois
    /// TREINO B. A versão antiga só propunha o mais recente — o intermédio perdia-se para sempre.</summary>
    [Fact]
    public void EscolherPendentes_DoisWorkoutsDepoisDaAncora_DevolveAmbosPorOrdemCronologica()
    {
        var porDia = SyncPlanner.PorDiaDeTreino(new List<LyftaWorkout>
        {
            Workout(30, "TREINO B (PULL)", "2025-10-30"), // propositadamente fora de ordem
            Workout(15, "TREINO B (PULL)", "2025-10-15"), // âncora (última semana escrita)
            Workout(22, "TREINO B (PULL)", "2025-10-22"), // o que a versão antiga saltava
            Workout(8, "TREINO B (PULL)", "2025-10-08"),  // anterior à âncora
        }, "TREINO B");

        var pendentes = SyncPlanner.EscolherPendentes(porDia, ancora: porDia.Single(w => w.Id == 15));

        Assert.Equal(new long[] { 22, 30 }, Ids(pendentes));
    }

    [Fact]
    public void EscolherPendentes_AncoraEOMaisRecente_NaoHaNadaPendente()
    {
        // Conteúdo igual em semanas diferentes não interessa: decide-se pela identidade da âncora.
        var antigo = Workout(100, "TREINO A", "2025-01-02");
        var recente = Workout(200, "TREINO A", "2025-01-09");

        Assert.Empty(SyncPlanner.EscolherPendentes(new[] { antigo, recente }, ancora: recente));

        // Um workout GENUINAMENTE novo volta a aparecer — e o antigo não é ressuscitado.
        var novo = Workout(300, "TREINO A", "2025-01-16");
        Assert.Equal(new long[] { 300 }, Ids(SyncPlanner.EscolherPendentes(new[] { antigo, recente, novo }, ancora: recente)));
    }

    [Fact]
    public void EscolherPendentes_AncoraNumDiaComDoisLancamentos_ODiaInteiroContaComoSincronizado()
    {
        // A âncora (registada pela app) foi o lançamento das 08:00; PorDiaDeTreino guarda o das
        // 18:00 desse mesmo dia — não pode ser proposto como "novo".
        var manha = Workout(1, "TREINO A", "2025-01-02T08:00:00");
        var tarde = Workout(2, "TREINO A", "2025-01-02T18:00:00");
        var seguinte = Workout(3, "TREINO A", "2025-01-09T10:00:00");
        var porDia = SyncPlanner.PorDiaDeTreino(new[] { manha, tarde, seguinte }, "TREINO A");

        var pendentes = SyncPlanner.EscolherPendentes(porDia, ancora: manha);

        Assert.Equal(new long[] { 3 }, Ids(pendentes));
    }

    [Fact]
    public void EscolherPendentes_AncoraComDataInvalida_CaiParaSoOMaisRecente()
    {
        var porDia = new[]
        {
            Workout(1, "TREINO A", "2025-01-02"),
            Workout(2, "TREINO A", "2025-01-09"),
        };

        var pendentes = SyncPlanner.EscolherPendentes(porDia, ancora: Workout(99, "TREINO A", "data-invalida"));

        Assert.Equal(new long[] { 2 }, Ids(pendentes));
    }

    // ---------------------------------------------------------------- IdentificarWorkoutDaSemana

    /// <summary>Função de comparação dos testes: (iguais, total) fixo por workout.</summary>
    private static Func<LyftaWorkout, (int iguais, int total)> Comparacao(IReadOnlyDictionary<long, (int, int)> porId)
        => w => porId[w.Id];

    [Fact]
    public void IdentificarWorkoutDaSemana_EscolheOQueTemMaisLinhasIguais()
    {
        var porDia = new[]
        {
            Workout(15, "TREINO B", "2025-10-15"),
            Workout(22, "TREINO B", "2025-10-22"),
            Workout(30, "TREINO B", "2025-10-30"),
        };
        var comparacao = Comparacao(new Dictionary<long, (int, int)> { [15] = (4, 7), [22] = (7, 7), [30] = (5, 7) });

        var w = SyncPlanner.IdentificarWorkoutDaSemana(porDia, comparacao);

        Assert.Equal(22, w?.Id);
    }

    /// <summary>Cenário 3: duas sessões seguidas com conteúdo idêntico. Em empate fica o mais antigo —
    /// assim o mais recente continua a ser proposto em vez de se perder em silêncio.</summary>
    [Fact]
    public void IdentificarWorkoutDaSemana_EmpateEntreSessoesIguais_FicaOMaisAntigo()
    {
        var porDia = new[]
        {
            Workout(22, "TREINO B", "2025-10-22"),
            Workout(30, "TREINO B", "2025-10-30"),
        };
        var comparacao = Comparacao(new Dictionary<long, (int, int)> { [22] = (2, 2), [30] = (2, 2) });

        var w = SyncPlanner.IdentificarWorkoutDaSemana(porDia, comparacao);

        Assert.Equal(22, w?.Id);
    }

    [Theory]
    [InlineData(1, 2)] // exatamente metade não chega
    [InlineData(3, 7)]
    [InlineData(0, 0)] // workout sem nenhum valor a comparar
    public void IdentificarWorkoutDaSemana_MetadeOuMenosDasLinhasIguais_DevolveNull(int iguais, int total)
    {
        var porDia = new[] { Workout(1, "TREINO A", "2025-01-02") };

        var w = SyncPlanner.IdentificarWorkoutDaSemana(porDia, _ => (iguais, total));

        Assert.Null(w);
    }

    [Fact]
    public void IdentificarWorkoutDaSemana_MaisDeMetadeIguais_ToleraCelulasCorrigidasAMao()
    {
        var porDia = new[] { Workout(1, "TREINO A", "2025-01-02") };

        Assert.Equal(1, SyncPlanner.IdentificarWorkoutDaSemana(porDia, _ => (2, 3))?.Id);
    }

    [Fact]
    public void IdentificarWorkoutDaSemana_SemWorkouts_DevolveNull()
    {
        Assert.Null(SyncPlanner.IdentificarWorkoutDaSemana(Array.Empty<LyftaWorkout>(), _ => (1, 1)));
    }

    // ---------------------------------------------------------------- PorDiaDeTreino

    [Fact]
    public void PorDiaDeTreino_TreinosQueAtravessamFronteiraDeSemanaIso_CadaUmTemOSeu()
    {
        // TREINO A à quinta-feira, TREINO B ao domingo da semana ISO seguinte. A versão antiga
        // ("semana ISO mais recente entre todos os treinos") só devolvia um dos dois, porque
        // olhava para a semana ISO do conjunto, não para o dia de calendário de cada treino.
        const string dataQuinta = "2025-01-02";
        const string dataDomingoSemanaSeguinte = "2025-01-12";

        var semanaQuinta = ISOWeek.GetWeekOfYear(DateTime.Parse(dataQuinta, CultureInfo.InvariantCulture));
        var semanaDomingo = ISOWeek.GetWeekOfYear(DateTime.Parse(dataDomingoSemanaSeguinte, CultureInfo.InvariantCulture));
        Assert.NotEqual(semanaQuinta, semanaDomingo); // confirma a premissa do teste antes de validar o fix

        var workouts = new List<LyftaWorkout>
        {
            Workout(1, "TREINO A (PUSH)", dataQuinta),
            Workout(2, "TREINO B (PULL)", dataDomingoSemanaSeguinte),
        };

        Assert.Equal(new long[] { 1 }, Ids(SyncPlanner.EscolherPendentes(SyncPlanner.PorDiaDeTreino(workouts, "TREINO A"), null)));
        Assert.Equal(new long[] { 2 }, Ids(SyncPlanner.EscolherPendentes(SyncPlanner.PorDiaDeTreino(workouts, "TREINO B"), null)));
    }

    [Fact]
    public void PorDiaDeTreino_ColapsaWorkoutsDoMesmoDiaEOrdenaCronologicamente()
    {
        var workouts = new List<LyftaWorkout>
        {
            Workout(1, "TREINO A", "2025-01-02T08:00:00"), // dia 1, mais cedo
            Workout(2, "TREINO A", "2025-01-02T18:00:00"), // dia 1, mais tarde -> deve prevalecer
            Workout(3, "TREINO A", "2025-01-09T10:00:00"), // dia 2
            Workout(4, "TREINO A", "2025-01-16T10:00:00"), // dia 3
        };

        var porDia = SyncPlanner.PorDiaDeTreino(workouts, "TREINO A");

        Assert.Equal(3, porDia.Count);
        Assert.Equal(2, porDia[0].Id); // dia 1 — o mais recente das duas entradas desse dia
        Assert.Equal(3, porDia[1].Id); // dia 2
        Assert.Equal(4, porDia[2].Id); // dia 3
    }

    [Fact]
    public void PorDiaDeTreino_IgnoraOutrosTreinosEDevolveVazioSeNaoHouverDados()
    {
        var workouts = new List<LyftaWorkout>
        {
            Workout(1, "TREINO B", "2025-01-02"),
        };

        var porDia = SyncPlanner.PorDiaDeTreino(workouts, "TREINO A");

        Assert.Empty(porDia);
    }

    [Fact]
    public void PorDiaDeTreino_IgnoraWorkoutsComTituloNaoReconhecidoSemRebentar()
    {
        var workouts = new List<LyftaWorkout>
        {
            Workout(1, "Cardio matinal", "2025-01-02"),
            Workout(2, "", "2025-01-03"),
            Workout(3, "TREINO C (LEGS)", "2025-01-04"),
        };

        Assert.Equal(new long[] { 3 }, Ids(SyncPlanner.PorDiaDeTreino(workouts, "TREINO C")));
    }

    [Fact]
    public void PorDiaDeTreino_IgnoraWorkoutsComDataInvalidaSemRebentar()
    {
        var workouts = new List<LyftaWorkout>
        {
            Workout(1, "TREINO A", "data-invalida"),
            Workout(2, "TREINO A", ""),
        };

        var porDia = SyncPlanner.PorDiaDeTreino(workouts, "TREINO A");

        Assert.Empty(porDia);
        Assert.Empty(SyncPlanner.EscolherPendentes(porDia, null));
    }
}
