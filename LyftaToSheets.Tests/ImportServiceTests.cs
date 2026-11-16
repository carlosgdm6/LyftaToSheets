using LyftaToSheets.Lyfta;
using LyftaToSheets.Models;
using LyftaToSheets.Services;
using LyftaToSheets.Sheets;
using Microsoft.Extensions.Logging.Abstractions;

namespace LyftaToSheets.Tests;

public class ImportServiceTests
{
    private static (ImportService import, FakeSheetsGateway gateway, FakeLyftaClient lyfta, FakeSyncStateStore syncState)
        CriarCenario()
    {
        var gateway = FakeSheetsGateway.GrelhaPadrao();
        var mesociclo = new MesocicloService(gateway, NullLogger<MesocicloService>.Instance);
        var lyfta = new FakeLyftaClient();
        var syncState = new FakeSyncStateStore();
        var import = new ImportService(lyfta, mesociclo, syncState, NullLogger<ImportService>.Instance);
        return (import, gateway, lyfta, syncState);
    }

    private static LyftaWorkout WorkoutTreinoA(long id = 1, string data = "2025-01-02") => new()
    {
        Id = id,
        Title = "TREINO A (PUSH)",
        WorkoutPerformDate = data,
        Exercises = new List<LyftaExercise>
        {
            new() { ExerciseName = "Supino Reto", Sets = new List<LyftaSet> { new() { Reps = "10", Weight = "30" } } },
            new() { ExerciseName = "Remada Curvada", Sets = new List<LyftaSet> { new() { Reps = "8", Weight = "40" } } },
        }
    };

    private static LyftaWorkout WorkoutTreinoBComExercicioExtra(long id = 2, string data = "2025-01-03") => new()
    {
        Id = id,
        Title = "TREINO B (PULL)",
        WorkoutPerformDate = data,
        Exercises = new List<LyftaExercise>
        {
            new() { ExerciseName = "Agachamento Livre", Sets = new List<LyftaSet> { new() { Reps = "12", Weight = "50" } } },
            new() { ExerciseName = "Extra Exercicio", Sets = new List<LyftaSet> { new() { Reps = "5", Weight = "20" } } },
        }
    };

    [Fact]
    public async Task GerarPreviewAsync_ProposeTreinoNovoComMapeamentoPosicionalENaProximaSemanaLivre()
    {
        var (import, _, lyfta, _) = CriarCenario();
        lyfta.Workouts.Add(WorkoutTreinoA());

        var previews = await import.GerarPreviewAsync();

        var previewA = Assert.Single(previews, p => p.Nome == "TREINO A");
        Assert.Equal(2, previewA.Semana); // TREINO A já tem a semana 1 preenchida na grelha padrão
        Assert.Equal(1, previewA.LyftaWorkoutId);
        Assert.Equal("2025-01-02", previewA.DataLyfta);
        // A semana 1 da grelha padrão ("3x10(30)") não corresponde a nenhum workout do Lyfta → o único
        // aviso é o de "não identificado"; nenhum aviso de mapeamento (2 exercícios de cada lado).
        var aviso = Assert.Single(previewA.Avisos);
        Assert.StartsWith("Não consegui identificar", aviso);
        Assert.Equal(2, previewA.Linhas.Count);
        Assert.Equal("Supino", previewA.Linhas[0].ExercicioFolha);
        Assert.Equal("Supino Reto", previewA.Linhas[0].ExercicioLyfta);
        Assert.Equal("1x10(30)", previewA.Linhas[0].Valor);
        Assert.Equal("Remada", previewA.Linhas[1].ExercicioFolha);
        Assert.Equal("1x8(40)", previewA.Linhas[1].Valor);
    }

    [Fact]
    public async Task GerarPreviewAsync_AdicionaAvisoQuandoNumeroDeExerciciosDifere()
    {
        var (import, _, lyfta, _) = CriarCenario();
        lyfta.Workouts.Add(WorkoutTreinoBComExercicioExtra()); // folha tem 1 exercício (Agachamento), Lyfta tem 2

        var previews = await import.GerarPreviewAsync();

        var previewB = Assert.Single(previews, p => p.Nome == "TREINO B");
        Assert.Equal(1, previewB.Semana);
        Assert.Single(previewB.Avisos);
        Assert.Contains("1 exercícios", previewB.Avisos[0]);
        Assert.Contains("Lyfta tem 2", previewB.Avisos[0]);
        Assert.Single(previewB.Linhas); // mapeamento posicional limitado ao menor dos dois tamanhos
        Assert.Equal("Agachamento", previewB.Linhas[0].ExercicioFolha);
        Assert.Equal("Agachamento Livre", previewB.Linhas[0].ExercicioLyfta);
        Assert.Equal("1x12(50)", previewB.Linhas[0].Valor);
    }

    [Fact]
    public async Task GerarPreviewAsync_NaoProposeTreinoCujoWorkoutMaisRecenteJaEstaRegistado()
    {
        var (import, _, lyfta, syncState) = CriarCenario();
        var workoutA = WorkoutTreinoA(id: 1, data: "2025-01-02");
        lyfta.Workouts.Add(workoutA);
        lyfta.Workouts.Add(WorkoutTreinoBComExercicioExtra());
        // A grelha padrão tem dados na semana 1 de TREINO A — o registo aponta para lá. (Antes usava
        // semana 0; um registo sem semana já não pode ser confirmado pela posição na folha — ver o
        // teste seguinte.)
        syncState.Definir("TREINO A", semana: 1, workoutA.Id, workoutA.WorkoutPerformDate);

        var previews = await import.GerarPreviewAsync();

        Assert.DoesNotContain(previews, p => p.Nome == "TREINO A");
        Assert.Contains(previews, p => p.Nome == "TREINO B");
    }

    /// <summary>Registos migrados do formato antigo do sync_state.json não sabem a semana (Semana = 0),
    /// por isso a folha não os consegue confirmar pela posição — mas, se o conteúdo do workout estiver
    /// mesmo escrito na folha, é reconhecido por aí e não volta a ser proposto.</summary>
    [Fact]
    public async Task GerarPreviewAsync_RegistoAntigoSemSemana_NaoReproposeSeOConteudoJaEstaNaFolha()
    {
        var (import, gateway, lyfta, syncState) = CriarCenario();
        var workoutA = new LyftaWorkout
        {
            Id = 1,
            Title = "TREINO A (PUSH)",
            WorkoutPerformDate = "2025-01-02",
            Exercises = new List<LyftaExercise>
            {
                // 3x10(30) — exatamente o que a grelha padrão já tem no Supino, semana 1.
                new() { ExerciseName = "Supino Reto", Sets = Enumerable.Range(0, 3).Select(_ => new LyftaSet { Reps = "10", Weight = "30" }).ToList() },
                new() { ExerciseName = "Remada Curvada", Sets = new List<LyftaSet> { new() { Reps = "8", Weight = "40" } } },
            }
        };
        lyfta.Workouts.Add(workoutA);
        await gateway.GravarLoteAsync(new[] { (4, SheetGridParser.ColunaDaSemana(1), "1x8(40)") }); // Remada, semana 1
        syncState.Definir("TREINO A", semana: 0, workoutA.Id, workoutA.WorkoutPerformDate);

        var previews = await import.GerarPreviewAsync();

        Assert.DoesNotContain(previews, p => p.Nome == "TREINO A");
    }

    /// <summary>Reproduz o relato real do utilizador: a app tinha escrito corretamente, mas depois a
    /// célula ficou vazia na folha (ex: apagada à mão sem querer). A memória local continua a dizer
    /// "já sincronizado" — mas como a folha já não tem os dados, a app tem de propor o treino outra
    /// vez em vez de confiar cegamente no que acha que já fez.</summary>
    [Fact]
    public async Task GerarPreviewAsync_VoltaAProporTreinoSeACelulaRegistadaComoSincronizadaEstiverVaziaNaFolha()
    {
        var (import, _, lyfta, syncState) = CriarCenario();
        var workoutA = WorkoutTreinoA(id: 1, data: "2025-01-02");
        lyfta.Workouts.Add(workoutA);
        // Estado diz que este workout já foi escrito na semana 5 — mas a grelha padrão não tem
        // nada escrito na semana 5 para TREINO A (só a semana 1 do Supino está preenchida).
        syncState.Definir("TREINO A", semana: 5, workoutA.Id, workoutA.WorkoutPerformDate);

        var previews = await import.GerarPreviewAsync();

        var previewA = Assert.Single(previews, p => p.Nome == "TREINO A");
        Assert.Equal(1, previewA.LyftaWorkoutId); // continua a ser o mesmo workout — não há nada de novo no Lyfta
    }

    /// <summary>Contraprova do teste anterior: se a semana registada AINDA tem dados na folha, o
    /// estado continua a contar como sincronizado — não se propõe o treino outra vez à toa.</summary>
    [Fact]
    public async Task GerarPreviewAsync_NaoProposeTreinoSeACelulaRegistadaAindaTemDadosNaFolha()
    {
        var (import, _, lyfta, syncState) = CriarCenario();
        var workoutA = WorkoutTreinoA(id: 1, data: "2025-01-02");
        lyfta.Workouts.Add(workoutA);
        // A grelha padrão TEM dados na semana 1 para TREINO A (Supino) — estado aponta exatamente para lá.
        syncState.Definir("TREINO A", semana: 1, workoutA.Id, workoutA.WorkoutPerformDate);

        var previews = await import.GerarPreviewAsync();

        Assert.DoesNotContain(previews, p => p.Nome == "TREINO A");
    }

    /// <summary>Reproduz o segundo relato real do utilizador: clicar numa célula já preenchida na
    /// Visão Geral para a reenviar dava "não encontrei o treino do Lyfta correspondente", mesmo a
    /// célula tendo dados. Causa: a posição cronológica (PorDiaDeTreino) desalinha sempre que há
    /// menos dias de Lyfta do que a semana pedida — ex: a folha tem semanas sem workout
    /// correspondente direto (preenchidas à mão, semanas puladas). Com o histórico exato guardado
    /// por esta app, o reenvio vai buscar o workout certo por identidade, nunca por posição.</summary>
    [Fact]
    public async Task GerarPreviewParaSemanaAsync_UsaIdentidadeDoHistoricoQuandoPosicaoCronologicaNaoChegaLa()
    {
        var (import, _, lyfta, syncState) = CriarCenario();
        var workoutAntigo = WorkoutTreinoA(id: 10, data: "2025-01-01");
        var workoutRecente = WorkoutTreinoA(id: 20, data: "2025-01-08");
        lyfta.Workouts.Add(workoutAntigo);
        lyfta.Workouts.Add(workoutRecente);
        // Só há 2 dias de TREINO A no Lyfta — por posição cronológica, a semana 31 nunca seria
        // alcançável (PorDiaDeTreino só tem 2 entradas). O histórico sabe exatamente qual workout
        // foi escrito lá.
        syncState.Definir("TREINO A", semana: 31, workoutId: workoutRecente.Id, workoutRecente.WorkoutPerformDate);

        var preview = await import.GerarPreviewParaSemanaAsync("TREINO A", 31);

        Assert.NotNull(preview);
        Assert.Equal(20, preview!.LyftaWorkoutId);
        Assert.Equal(31, preview.Semana);
    }

    /// <summary>Semanas escritas antes de este histórico existir (ou nunca sincronizadas por esta
    /// app) continuam a funcionar pelo método antigo — melhor esforço por posição cronológica.</summary>
    [Fact]
    public async Task GerarPreviewParaSemanaAsync_SemHistorico_UsaPosicaoCronologicaComoRecurso()
    {
        var (import, _, lyfta, _) = CriarCenario();
        var workout1 = WorkoutTreinoA(id: 1, data: "2025-01-02");
        var workout2 = WorkoutTreinoA(id: 2, data: "2025-01-09");
        lyfta.Workouts.Add(workout1);
        lyfta.Workouts.Add(workout2);

        var preview = await import.GerarPreviewParaSemanaAsync("TREINO A", 2);

        Assert.NotNull(preview);
        Assert.Equal(2, preview!.LyftaWorkoutId); // 2º dia de calendário = workout2
    }

    [Fact]
    public async Task GerarPreviewParaSemanaAsync_TreinoNaoExisteNaFolha_DevolveNull()
    {
        var (import, _, lyfta, _) = CriarCenario();
        lyfta.Workouts.Add(WorkoutTreinoA());

        var preview = await import.GerarPreviewParaSemanaAsync("TREINO Z", 1);

        Assert.Null(preview);
    }

    [Fact]
    public async Task GravarAsync_EscreveNaFolhaERegistaOEstadoDeSincronizacaoComOIdCerto()
    {
        var (import, gateway, lyfta, syncState) = CriarCenario();
        lyfta.Workouts.Add(WorkoutTreinoA());
        var previews = await import.GerarPreviewAsync();
        var previewA = previews.Single(p => p.Nome == "TREINO A");

        await import.GravarAsync(previewA);

        var colSemana2 = SheetGridParser.ColunaDaSemana(2);
        Assert.Equal("1x10(30)", SheetGridParser.ObterValor(
            gateway.Rows.Select(r => (IList<object>)r).ToList(), linha1Based: 3, coluna0Based: colSemana2));
        Assert.Equal("1x8(40)", SheetGridParser.ObterValor(
            gateway.Rows.Select(r => (IList<object>)r).ToList(), linha1Based: 4, coluna0Based: colSemana2));

        var registo = Assert.Single(syncState.Registos);
        Assert.Equal("TREINO A", registo.treino);
        Assert.Equal(1, registo.workoutId);
        Assert.Equal("2025-01-02", registo.workoutData);
        Assert.Equal(2, registo.semana);
    }

    [Fact]
    public async Task GravarAsync_NaoRegistaEstadoSeAGravacaoNaFolhaFalhar()
    {
        var (import, gateway, lyfta, syncState) = CriarCenario();
        lyfta.Workouts.Add(WorkoutTreinoA());
        var previews = await import.GerarPreviewAsync();
        var previewA = previews.Single(p => p.Nome == "TREINO A");
        gateway.LancarExcecaoAoGravar = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => import.GravarAsync(previewA));

        Assert.Empty(syncState.Registos);
    }

    // ------------------------------------------------------------------------------------------
    // Cenários reais de outubro: folha "grande" (TREINO A e B, 2 exercícios cada, 30 semanas já
    // preenchidas com "3x10(31)".."3x10(60)"). Linhas 1-based: A → 3 (Supino) e 4 (Remada);
    // B → 8 (Supino) e 9 (Remada). Os workouts do Lyfta usam pesos ≥ 70 para nunca coincidirem por
    // acaso com as 30 semanas genéricas.
    // ------------------------------------------------------------------------------------------

    private const int LinhaBSupino = 8;
    private const int LinhaBRemada = 9;

    private static (ImportService import, FakeSheetsGateway gateway, FakeLyftaClient lyfta, FakeSyncStateStore syncState)
        CriarCenarioGrelhaReal()
    {
        var gateway = FakeSheetsGateway.GrelhaGrande(numBlocos: 2, nomesExercicios: new[] { "Supino", "Remada" }, semanasPreenchidas: 30);
        var mesociclo = new MesocicloService(gateway, NullLogger<MesocicloService>.Instance);
        var lyfta = new FakeLyftaClient();
        var syncState = new FakeSyncStateStore();
        var import = new ImportService(lyfta, mesociclo, syncState, NullLogger<ImportService>.Instance);
        return (import, gateway, lyfta, syncState);
    }

    /// <summary>Workout com 2 exercícios, cada um 1 série de 10 reps a <paramref name="peso"/> kg —
    /// na folha fica "1x10(peso)" nas duas linhas.</summary>
    private static LyftaWorkout WorkoutComPeso(long id, string treino, string data, int peso) => new()
    {
        Id = id,
        Title = treino,
        WorkoutPerformDate = data,
        Exercises = new List<LyftaExercise>
        {
            new() { ExerciseName = "Supino", Sets = new List<LyftaSet> { new() { Reps = "10", Weight = peso.ToString() } } },
            new() { ExerciseName = "Remada", Sets = new List<LyftaSet> { new() { Reps = "10", Weight = peso.ToString() } } },
        }
    };

    /// <summary>Simula outra instância da app (ou o utilizador à mão) a escrever uma semana de TREINO B
    /// na folha partilhada — sem passar pelo estado local desta instância.</summary>
    private static Task EscreverSemanaB(FakeSheetsGateway gateway, int semana, string supino, string remada)
        => gateway.GravarLoteAsync(new[]
        {
            (LinhaBSupino, SheetGridParser.ColunaDaSemana(semana), supino),
            (LinhaBRemada, SheetGridParser.ColunaDaSemana(semana), remada),
        });

    /// <summary>Bug real 1: passou uma semana sem sincronizar (o token do Google expirou) e entretanto
    /// houve dois TREINO B. A versão antiga só propunha o mais recente — o de 22/10 perdia-se. Agora
    /// os dois são propostos, em semanas consecutivas, por ordem cronológica.</summary>
    [Fact]
    public async Task GerarPreviewAsync_DoisWorkoutsDoMesmoTreinoDesdeAUltimaSincronizacao_PropoeAmbosEmSemanasConsecutivas()
    {
        var (import, _, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(14, "TREINO A (PUSH)", "2025-10-14", peso: 70));
        lyfta.Workouts.Add(WorkoutComPeso(23, "TREINO A (PUSH)", "2025-10-23", peso: 74));
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        syncState.Definir("TREINO A", semana: 30, workoutId: 14, "2025-10-14");
        syncState.Definir("TREINO B", semana: 30, workoutId: 15, "2025-10-15");

        var previews = await import.GerarPreviewAsync();

        // Ordenado por semana; dentro da mesma semana, pela ordem dos blocos na folha.
        Assert.Equal(
            new[] { ("TREINO A", 31, 23L), ("TREINO B", 31, 22L), ("TREINO B", 32, 30L) },
            previews.Select(p => (p.Nome, p.Semana, p.LyftaWorkoutId)));
        Assert.Equal("1x10(72)", previews[1].Linhas[0].Valor);
        Assert.Equal("1x10(73)", previews[2].Linhas[0].Valor);
        Assert.Equal(previews.Count, previews.Select(p => p.Chave).Distinct().Count()); // a UI acompanha o progresso por Chave
    }

    /// <summary>Continuação do cenário 1: depois de gravar todas as propostas, uma nova sincronização
    /// não tem nada para propor — e cada workout ficou na sua semana.</summary>
    [Fact]
    public async Task GravarAsync_TodasAsPropostasEmAtraso_DepoisNaoHaNadaParaPropor()
    {
        var (import, gateway, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        syncState.Definir("TREINO B", semana: 30, workoutId: 15, "2025-10-15");

        foreach (var p in await import.GerarPreviewAsync())
            await import.GravarAsync(p);

        var rows = gateway.Rows.Select(r => (IList<object>)r).ToList();
        Assert.Equal("1x10(72)", SheetGridParser.ObterValor(rows, LinhaBSupino, SheetGridParser.ColunaDaSemana(31)));
        Assert.Equal("1x10(73)", SheetGridParser.ObterValor(rows, LinhaBSupino, SheetGridParser.ColunaDaSemana(32)));
        Assert.Equal(new[] { (22L, 31), (30L, 32) }, syncState.Registos.Select(r => (r.workoutId, r.semana)));

        Assert.Empty(await import.GerarPreviewAsync());
    }

    /// <summary>Bug real 2: duas instâncias da app (IIS e local), cada uma com o seu sync_state.json.
    /// A memória local desta diz que TREINO B foi sincronizado pela última vez na semana 30, mas a
    /// outra instância já escreveu as semanas 31 e 32 com o conteúdo exato dos treinos de 22/10 e
    /// 30/10. A versão antiga escrevia o de 30/10 OUTRA VEZ na semana 33 (duplicado).</summary>
    [Fact]
    public async Task GerarPreviewAsync_SemanasEscritasPorOutraInstancia_NaoProposeNadaParaEsseTreino()
    {
        var (import, gateway, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        syncState.Definir("TREINO B", semana: 30, workoutId: 15, "2025-10-15");
        await EscreverSemanaB(gateway, 31, "1x10(72)", "1x10(72)");
        await EscreverSemanaB(gateway, 32, "1x10(73)", "1x10(73)");

        var previews = await import.GerarPreviewAsync();

        Assert.DoesNotContain(previews, p => p.Nome == "TREINO B");
    }

    /// <summary>Variante do bug 2 em que esta instância nunca sincronizou nada (estado local vazio) —
    /// tudo o que está no Lyfta já foi escrito pela outra. Sem a leitura do conteúdo da folha, o mais
    /// recente seria proposto outra vez.</summary>
    [Fact]
    public async Task GerarPreviewAsync_EstadoLocalVazioEWorkoutJaEscritoPorOutraInstancia_NaoProposeNada()
    {
        var (import, gateway, lyfta, _) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        await EscreverSemanaB(gateway, 31, "1x10(72)", "1x10(72)");
        await EscreverSemanaB(gateway, 32, "1x10(73)", "1x10(73)");

        var previews = await import.GerarPreviewAsync();

        Assert.Empty(previews);
    }

    /// <summary>Bug real 3: duas sessões seguidas com conteúdo idêntico (mesmos pesos e reps) e só a
    /// primeira está na folha. A correspondência por conteúdo não pode "gastar" a mesma semana nas
    /// duas — a segunda tem de ser proposta.</summary>
    [Fact]
    public async Task GerarPreviewAsync_DuasSessoesIguaisESoAPrimeiraNaFolha_PropoeASegunda()
    {
        var (import, gateway, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 72)); // igual ao de 22/10
        syncState.Definir("TREINO B", semana: 30, workoutId: 15, "2025-10-15");
        await EscreverSemanaB(gateway, 31, "1x10(72)", "1x10(72)"); // só o de 22/10 foi escrito

        var previews = await import.GerarPreviewAsync();

        var previewB = Assert.Single(previews, p => p.Nome == "TREINO B");
        Assert.Equal(30, previewB.LyftaWorkoutId);
        Assert.Equal(32, previewB.Semana);
    }

    /// <summary>Caso real (semana 34 de C/D): o utilizador copiou à mão a semana anterior em vez de
    /// sincronizar. A semana copiada "gasta" o workout seguinte; como não há mais nenhum, não se propõe
    /// nada — antes esse workout era proposto para a semana a seguir à copiada.</summary>
    [Fact]
    public async Task GerarPreviewAsync_UltimaSemanaCopiadaDaAnterior_ContaComoOWorkoutSeguinte()
    {
        var (import, gateway, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        syncState.Definir("TREINO B", semana: 31, workoutId: 22, "2025-10-22");
        await EscreverSemanaB(gateway, 31, "1x10(72)", "1x10(72)");
        await EscreverSemanaB(gateway, 32, "1x10(72)", "1x10(72)"); // copiada à mão da 31

        Assert.DoesNotContain(await import.GerarPreviewAsync(), p => p.Nome == "TREINO B");

        // O próximo workout novo vai para a semana 33.
        lyfta.Workouts.Add(WorkoutComPeso(40, "TREINO B (PULL)", "2025-11-06", peso: 74));
        var previewB = Assert.Single(await import.GerarPreviewAsync(), p => p.Nome == "TREINO B");
        Assert.Equal((40L, 33), (previewB.LyftaWorkoutId, previewB.Semana));
    }

    /// <summary>Limite da correspondência por conteúdo: tem de coincidir MAIS de metade das linhas. Com
    /// 2 exercícios, 1 igual não chega — o workout continua a ser proposto (com o aviso de que a
    /// última semana não foi identificada).</summary>
    [Fact]
    public async Task GerarPreviewAsync_SoMetadeDasLinhasIguais_NaoContaComoJaEscrito()
    {
        var (import, gateway, lyfta, _) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        await EscreverSemanaB(gateway, 31, "1x10(72)", "1x10(99)");

        var previews = await import.GerarPreviewAsync();

        var previewB = Assert.Single(previews, p => p.Nome == "TREINO B");
        Assert.Equal(22, previewB.LyftaWorkoutId);
        Assert.Equal(32, previewB.Semana);
        Assert.Contains(previewB.Avisos, a => a.StartsWith("Não consegui identificar"));
    }

    /// <summary>A última semana preenchida tem dados que não correspondem a nenhum workout do Lyfta
    /// (preenchida/editada à mão) e o estado local não tem registo dela: sem âncora, propõe-se só o
    /// workout mais recente — nunca o histórico todo — com um aviso para o utilizador confirmar.</summary>
    [Fact]
    public async Task GerarPreviewAsync_UltimaSemanaNaoIdentificada_PropoeSoOMaisRecenteComAviso()
    {
        var (import, _, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        lyfta.Workouts.Add(WorkoutComPeso(30, "TREINO B (PULL)", "2025-10-30", peso: 73));
        // Registo de uma semana ANTIGA não serve de âncora — só a última preenchida (30) conta.
        syncState.Definir("TREINO B", semana: 29, workoutId: 15, "2025-10-15");

        var previews = await import.GerarPreviewAsync();

        var previewB = Assert.Single(previews, p => p.Nome == "TREINO B");
        Assert.Equal(30, previewB.LyftaWorkoutId);
        Assert.Equal(31, previewB.Semana);
        var aviso = Assert.Single(previewB.Avisos);
        Assert.StartsWith("Não consegui identificar", aviso);
        Assert.Contains("semana 30", aviso);
    }

    /// <summary>Contraprova: quando a âncora é identificada (pelo estado), as propostas não levam o
    /// aviso de "não identificado".</summary>
    [Fact]
    public async Task GerarPreviewAsync_AncoraIdentificada_PropostasSemAvisoDeNaoIdentificado()
    {
        var (import, _, lyfta, syncState) = CriarCenarioGrelhaReal();
        lyfta.Workouts.Add(WorkoutComPeso(15, "TREINO B (PULL)", "2025-10-15", peso: 71));
        lyfta.Workouts.Add(WorkoutComPeso(22, "TREINO B (PULL)", "2025-10-22", peso: 72));
        syncState.Definir("TREINO B", semana: 30, workoutId: 15, "2025-10-15");

        var previews = await import.GerarPreviewAsync();

        var previewB = Assert.Single(previews, p => p.Nome == "TREINO B");
        Assert.Empty(previewB.Avisos);
    }

    [Fact]
    public async Task GerarPreviewAsync_UmaCelulaCorrigidaAMaoEmTres_ContinuaAContarComoJaEscrito()
    {
        // Folha com 3 exercícios por bloco: 2 de 3 iguais > metade → reconhecido.
        var gateway = FakeSheetsGateway.GrelhaGrande(numBlocos: 1, nomesExercicios: new[] { "Supino", "Remada", "Prancha" }, semanasPreenchidas: 30);
        var mesociclo = new MesocicloService(gateway, NullLogger<MesocicloService>.Instance);
        var lyfta = new FakeLyftaClient();
        var import = new ImportService(lyfta, mesociclo, new FakeSyncStateStore(), NullLogger<ImportService>.Instance);
        var workout = WorkoutComPeso(22, "TREINO A (PUSH)", "2025-10-22", peso: 72);
        workout.Exercises!.Add(new LyftaExercise { ExerciseName = "Prancha", Sets = new List<LyftaSet> { new() { Reps = "10", Weight = "72" } } });
        lyfta.Workouts.Add(workout);
        int col = SheetGridParser.ColunaDaSemana(31);
        await gateway.GravarLoteAsync(new[] { (3, col, "1x10(72)"), (4, col, "1x10(72)"), (5, col, "1x12(72)") }); // Prancha corrigida à mão

        var previews = await import.GerarPreviewAsync();

        Assert.Empty(previews);
    }
}
