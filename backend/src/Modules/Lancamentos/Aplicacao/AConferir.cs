using GestorFinanceiro.Modules.Contas.Contracts;
using GestorFinanceiro.Modules.Lancamentos.Contracts;
using GestorFinanceiro.Modules.Lancamentos.Dominio;
using GestorFinanceiro.Modules.Lancamentos.Infra;
using GestorFinanceiro.SharedKernel.Aplicacao;
using GestorFinanceiro.SharedKernel.Seguranca;
using Microsoft.EntityFrameworkCore;

namespace GestorFinanceiro.Modules.Lancamentos.Aplicacao;

/// <summary>
/// A caixa "A conferir" (Fase 2, D11, Tarefa 6.1). Cada resolução deixa o item RESOLVIDO; nada é apagado. Resolver de novo
/// um item resolvido não faz nada (não duplica). "Deixar para depois" não muda nada. Sob a trava do casal (a mesma do
/// reconhecimento e da importação) e a das contas envolvidas. Mensagens sem dado do lançamento (regra 5).
/// </summary>
internal sealed class AConferir(LancamentosDbContext db, IUsuarioAtual atual, IConsultaDeContas contas, Pareamento pareamento, ICofre cofre,
    IContasLigadas contasLigadas, ServicoDeCategorias categorias)
{
    internal const string TituloSemOutroLado = "O outro lado ainda não veio do banco nessa conta. Tente depois da próxima sincronização.";
    internal const string TituloGrupoIndisponivel = "O grupo foi arquivado ou não vem mais do banco. Atualize a página.";
    internal const string TituloAjusteJaFeito = "O saldo inicial deste grupo já foi ajustado com esta diferença. Atualize a página.";
    internal const string TituloSemDebitoDoAporte =
        "Não achei, nessa conta, um débito do mesmo valor até 5 dias antes ou depois da aplicação. Escolha outra conta, ou resolva pela aplicação na conta de origem.";
    internal const string TituloJaResolvido = "Este item já foi resolvido. Atualize a página.";

    /// <summary>D24: o 409 do IR/IOF diz a categoria do ajuste do dia e como trocá-la (o nome é do próprio casal).</summary>
    internal static string TituloAjusteEmOutraCategoria(string categoria) =>
        $"O ajuste deste dia já está em “{categoria}”. Escolha a mesma, ou mude a categoria do ajuste em Lançamentos.";
    internal const string TituloOutroLadoAmbiguo = "Há mais de um lançamento que pode ser o outro lado nessa conta. Resolva pelo extrato.";
    private const int DiasDoOutroLado = 5;
    /// <summary>Até quantos dias antes da aplicação nova aparecer o aporte dela pode ter sido resolvido (B4).</summary>
    private const int DiasDoAporteAnterior = 30;

    /// <summary>
    /// As opções do item. A linha que o banco tirou, ou que já virou transferência por outro caminho, não tem mais o que
    /// decidir: só "Ciente" (revisão do E6a, D1; antes, toda opção dava 409 e o item ficava aberto para sempre).
    /// </summary>
    internal static IReadOnlyList<string> Opcoes(ItemAConferir item, bool linhaIndisponivel = false, bool grupoEspera = false) => linhaIndisponivel
        ? [ResolucaoDoItem.Ciente]
        // Revisão do E6b, D5: com aporte, resgate, diferença acumulada ou aplicação nova em aberto, a diferença negativa pode ser
        // esse dinheiro em trânsito; ela espera (nunca se lança IR/IOF com um valor que vai mudar).
        : grupoEspera && item.Tipo == TipoDeItemAConferir.DiferencaNegativa ? [ResolucaoDoItem.DeixarParaDepois]
        : item.Tipo switch
    {
        TipoDeItemAConferir.TransferenciaSemPar =>
            [ResolucaoDoItem.Transferencia, item.ValorCentavos < 0 ? ResolucaoDoItem.Gasto : ResolucaoDoItem.Receita, ResolucaoDoItem.DeixarParaDepois],
        // Decisão 4: só IR/IOF ou taxa e deixar para depois. Não existe "resgate não identificado".
        TipoDeItemAConferir.DiferencaNegativa => [ResolucaoDoItem.IrIofTaxa, ResolucaoDoItem.DeixarParaDepois],
        // D24, Q3/Q4: a diferença acumulada é rendimento ou ajusta o saldo inicial; negativa, nunca rendimento.
        TipoDeItemAConferir.DiferencaAcumulada => item.ValorCentavos > 0
            ? [ResolucaoDoItem.Rendimento, ResolucaoDoItem.AjustarSaldoInicial, ResolucaoDoItem.DeixarParaDepois]
            : [ResolucaoDoItem.AjustarSaldoInicial, ResolucaoDoItem.IrIofTaxa, ResolucaoDoItem.DeixarParaDepois],
        // D24, Q1: aplicação nova é aporte, de uma conta do casal.
        TipoDeItemAConferir.AplicacaoNova => [ResolucaoDoItem.Aporte, ResolucaoDoItem.DeixarParaDepois],
        TipoDeItemAConferir.AporteOuResgate =>
            [item.ValorCentavos < 0 ? ResolucaoDoItem.Aporte : ResolucaoDoItem.Resgate, item.ValorCentavos < 0 ? ResolucaoDoItem.Gasto : ResolucaoDoItem.Receita,
             ResolucaoDoItem.DeixarParaDepois],
        _ => [ResolucaoDoItem.Ciente],
    };

    public async Task<IReadOnlyList<ItemAConferirDto>?> ListarAsync(CancellationToken ct)
    {
        if (atual.CasalId is null) return null;
        var itens = await db.ItensAConferir.AsNoTracking().Where(i => i.Estado == "ABERTO").OrderBy(i => i.Data).ThenBy(i => i.Id).ToListAsync(ct);
        if (itens.Count == 0) return [];
        var ids = itens.Where(i => i.TransacaoId is not null).Select(i => i.TransacaoId!.Value).ToList();
        // Sob o filtro SoftDelete: a pendente que sumiu (apagada) não mostra descrição (regra 9).
        var transacoes = await db.Transacoes.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var doCasal = (await contas.ListarAsync(ct)).ToDictionary(c => c.Id);
        var esperando = await GruposEsperandoAsync(ct);
        return itens.Select(i =>
            {
                var linha = i.TransacaoId is { } t ? transacoes.GetValueOrDefault(t) : null;
                return new ItemAConferirDto(i.Id, i.Tipo, i.ContaId, doCasal.GetValueOrDefault(i.ContaId)?.Apelido ?? "Conta removida", i.Data,
                    i.ValorCentavos, linha?.LerDescricaoDoBanco(cofre), Opcoes(i, Indisponivel(i, linha), esperando(i.ContaId)));
            })
            .ToList();
    }

    /// <summary>
    /// Os grupos que esperam: há aporte ou resgate aberto no casal (o dinheiro pode estar em trânsito para qualquer grupo), ou
    /// a diferença acumulada ou uma aplicação nova aberta no próprio grupo.
    /// </summary>
    private async Task<Func<Guid, bool>> GruposEsperandoAsync(CancellationToken ct)
    {
        var abertos = await db.ItensAConferir.AsNoTracking()
            .Where(i => i.Estado == "ABERTO" && (i.Tipo == TipoDeItemAConferir.AporteOuResgate || i.Tipo == TipoDeItemAConferir.DiferencaAcumulada
                                                 || i.Tipo == TipoDeItemAConferir.AplicacaoNova))
            .Select(i => new { i.Tipo, i.ContaId }).ToListAsync(ct);
        var movimento = abertos.Any(a => a.Tipo == TipoDeItemAConferir.AporteOuResgate);
        var doGrupo = abertos.Where(a => a.Tipo != TipoDeItemAConferir.AporteOuResgate).Select(a => a.ContaId).ToHashSet();
        return conta => movimento || doGrupo.Contains(conta);
    }

    public async Task<ResultadoDeLancamento> ResolverAsync(Guid id, ResolucaoDto pedido, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pedido);
        if (atual.CasalId is not { } casalId) return new ResultadoDeLancamento.NaoEncontrado();
        // Fora da transação: a categoria "Rendimentos" nasce com as padrão, e o Contas grava o saldo inicial na conexão dele
        // (com a trava da conta). O alvo é absoluto: repetir depois de uma falha dá o mesmo valor (D24, Q3/Q4).
        if (pedido.Opcao == ResolucaoDoItem.Rendimento) await categorias.GarantirPadraoAsync(casalId, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('lancamentos.casal:' || {casalId}::text, 0))", ct);
            var item = await db.ItensAConferir.FirstOrDefaultAsync(i => i.Id == id, ct);
            if (item is null) return new ResultadoDeLancamento.NaoEncontrado();
            // Repetir a mesma resolução não duplica (204); outra opção num item já resolvido (pelo banco, pelo outro cônjuge, numa
            // tela velha) é 409, para a tela não dizer que fez o que não fez (testador do E6b, achado 3).
            if (!item.Aberto)
                return pedido.Opcao == item.Resolucao ? new ResultadoDeLancamento.Feito() : new ResultadoDeLancamento.Recusado(TituloJaResolvido, 409);
            var linhaDoItem = item.TransacaoId is { } idDaLinha ? await db.Transacoes.AsNoTracking().FirstOrDefaultAsync(t => t.Id == idDaLinha, ct) : null;
            var esperando = await GruposEsperandoAsync(ct);
            if (pedido.Opcao is not { } opcao || !Opcoes(item, Indisponivel(item, linhaDoItem), esperando(item.ContaId)).Contains(opcao, StringComparer.Ordinal))
                return Invalido("opcao", "Escolha uma das opções deste item.");
            if (opcao == ResolucaoDoItem.DeixarParaDepois) return new ResultadoDeLancamento.Feito();

            // Diferença acumulada (D24, Q3/Q4), na trava do casal (os dois cônjuges não decidem ao mesmo tempo; revisão do E6b,
            // B1). Saldo inicial já no alvo: o ajuste foi feito e o item não fechou (caiu antes); fecha agora como ajuste, e
            // "é rendimento" ou IR/IOF não lançam a mesma diferença de novo.
            if (item.Tipo == TipoDeItemAConferir.DiferencaAcumulada)
            {
                var grupo = await contas.ObterAsync(item.ContaId, ct);
                if (grupo is not { Ligada: true, Arquivada: false })
                    return new ResultadoDeLancamento.Recusado(TituloGrupoIndisponivel, 409);
                if (grupo.SaldoInicialCentavos == item.SaldoInicialAlvoCentavos)
                {
                    item.Resolver(ResolucaoDoItem.AjustarSaldoInicial);
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return opcao == ResolucaoDoItem.AjustarSaldoInicial
                        ? new ResultadoDeLancamento.Feito()
                        : new ResultadoDeLancamento.Recusado(TituloAjusteJaFeito, 409);
                }
                // O Contas grava na conexão dele, com a trava da conta (esta transação não a tem); o alvo é absoluto, então
                // repetir depois de uma queda dá o mesmo valor.
                if (opcao == ResolucaoDoItem.AjustarSaldoInicial)
                    await contasLigadas.DefinirSaldoInicialAsync(grupo.Id, item.SaldoInicialAlvoCentavos!.Value, grupo.SaldoInicialEm, ct);
            }

            var recusa = opcao switch
            {
                ResolucaoDoItem.Ciente => null,
                ResolucaoDoItem.Gasto or ResolucaoDoItem.Receita => await DecidirCategoriaAsync(item, pedido.CategoriaId, ct),
                ResolucaoDoItem.IrIofTaxa => await LancarAjusteAsync(casalId, item, pedido.CategoriaId, ct),
                ResolucaoDoItem.Rendimento => await LancarRendimentoAcumuladoAsync(casalId, item, ct),
                ResolucaoDoItem.AjustarSaldoInicial => null, // feito acima, pelo Contas
                ResolucaoDoItem.Aporte when item.Tipo == TipoDeItemAConferir.AplicacaoNova => await AportarAplicacaoNovaAsync(item, pedido.ContaId, ct),
                ResolucaoDoItem.Transferencia or ResolucaoDoItem.Aporte or ResolucaoDoItem.Resgate => await ParearAsync(item, opcao, pedido.ContaId, ct),
                _ => Invalido("opcao", "Escolha uma das opções deste item."),
            };
            if (recusa is not null) return recusa;

            item.Resolver(opcao);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ResultadoDeLancamento.Feito();
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>A linha do item sumiu (apagada pelo banco, fora do filtro SoftDelete) ou já é transferência.</summary>
    private static bool Indisponivel(ItemAConferir item, Transacao? linha) =>
        item.TransacaoId is not null && item.Tipo != TipoDeItemAConferir.PendenteSumiu
        && (linha is null || linha.Natureza == NaturezaDaTransacao.Transferencia);

    private async Task<Transacao?> LinhaAsync(ItemAConferir item, CancellationToken ct)
    {
        if (item.TransacaoId is not { } id) return null;
        await TravaDeConta.TomarAsync(db, [item.ContaId], ct);
        return await db.Transacoes.FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    private async Task<ResultadoDeLancamento?> DecidirCategoriaAsync(ItemAConferir item, Guid? categoriaId, CancellationToken ct)
    {
        if (categoriaId is not { } id) return Invalido("categoriaId", "Escolha a categoria.");
        if (await LinhaAsync(item, ct) is not { } linha || linha.Natureza == NaturezaDaTransacao.Transferencia)
            return new ResultadoDeLancamento.Recusado("Este lançamento já não está disponível. Atualize a página.", 409);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('lancamentos.categoria:' || {id}::text, 0))", ct);
        var categoria = await db.Categorias.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (categoria is null) return Invalido("categoriaId", "Categoria não encontrada.");
        if (categoria.Arquivada) return new ResultadoDeLancamento.Recusado(Revisao.TituloCategoriaArquivada, 400);
        if (!SugestaoDeCategoria.Serve(categoria, linha.Natureza)) return Invalido("categoriaId", "A categoria não é do tipo do lançamento.");
        linha.DecidirCategoria(id);
        return null;
    }

    /// <summary>
    /// Transferência, aporte ou resgate com a conta escolhida: se ela é ligada e o outro lado veio do banco (valor oposto, até 5
    /// dias, único), as duas pernas do banco viram o par; se não veio e a conta é manual, ou é o grupo de investimento, o
    /// sistema cria o lado (par:&lt;id&gt;, D9, D10, D12).
    /// </summary>
    private async Task<ResultadoDeLancamento?> ParearAsync(ItemAConferir item, string opcao, Guid? contaId, CancellationToken ct)
    {
        if (contaId is not { } destinoId) return Invalido("contaId", "Escolha a outra conta.");
        var destino = await contas.ObterAsync(destinoId, ct);
        if (destino is null || destino.Arquivada) return Invalido("contaId", "Conta não encontrada.");
        if (destino.Id == item.ContaId) return Invalido("contaId", "Escolha outra conta.");
        if (opcao != ResolucaoDoItem.Transferencia && destino.Tipo is not ("POUPANCA" or "INVESTIMENTO"))
            return Invalido("contaId", "Aporte e resgate são com uma conta de poupança ou investimento.");

        await TravaDeConta.TomarAsync(db, [item.ContaId, destino.Id], ct);
        if (item.TransacaoId is not { } linhaId || await db.Transacoes.FirstOrDefaultAsync(t => t.Id == linhaId, ct) is not { } linha
                                                 || linha.Natureza == NaturezaDaTransacao.Transferencia)
            return new ResultadoDeLancamento.Recusado("Este lançamento já não está disponível. Atualize a página.", 409);

        var outros = await db.Transacoes
            .Where(t => t.ContaId == destino.Id && t.Origem == OrigemDaTransacao.OpenFinance && t.Natureza != NaturezaDaTransacao.Transferencia
                        && t.Parcela == null && t.Confirmacao == ConfirmacaoDaTransacao.Confirmada
                        && t.ValorCentavos == -linha.ValorCentavos && t.Data >= linha.Data.AddDays(-DiasDoOutroLado)
                        && t.Data <= linha.Data.AddDays(DiasDoOutroLado))
            .ToListAsync(ct);
        // Como no reconhecimento: só linha ainda não decidida pelo casal (a revisar, ou com código da E6 e sem item resolvido
        // como gasto ou receita); a que ele decidiu não vira perna de transferência por baixo (revisão do E6a, N1).
        var idsDosOutros = outros.Select(t => t.Id).ToList();
        var decididas = await db.ItensAConferir.AsNoTracking()
            .Where(i => i.TransacaoId != null && idsDosOutros.Contains(i.TransacaoId.Value) && i.Estado == "RESOLVIDO"
                        && (i.Resolucao == ResolucaoDoItem.Gasto || i.Resolucao == ResolucaoDoItem.Receita))
            .Select(i => i.TransacaoId!.Value).ToListAsync(ct);
        outros = outros.Where(t => (t.Revisao == RevisaoDaTransacao.ARevisar || CategoriasDoBanco.ReconhecidoNaProximaEtapa(t.CategoriaExterna))
                                   && !decididas.Contains(t.Id)).ToList();
        switch (outros)
        {
            case [var outro]:
                if (linha.ValorCentavos < 0) Pareamento.Parear(linha, outro);
                else Pareamento.Parear(outro, linha);
                // Os itens abertos do outro lado fecham junto, como pareados (revisão do E6a, D1 e rodada 2, N2).
                foreach (var doOutro in await db.ItensAConferir.Where(i => i.TransacaoId == outro.Id && i.Estado == "ABERTO").ToListAsync(ct))
                    doOutro.Resolver(ResolucaoDoItem.PareadoAutomaticamente);
                return null;
            case [_, _, ..]:
                return new ResultadoDeLancamento.Recusado(TituloOutroLadoAmbiguo, 409);
        }
        // Nada veio do banco: conta ligada que não é o grupo só recebe o lado quando ele vier do banco (opção B).
        if (destino.Ligada && destino.Tipo != "INVESTIMENTO") return new ResultadoDeLancamento.Recusado(TituloSemOutroLado, 409);
        // D24, Q1: o aporte no grupo é o dinheiro da aplicação nova de mesmo valor (a de data mais próxima, na janela), que fecha
        // junto, presa à perna. Só nesse caso a perna vai, no mínimo, para o saldo inicial do grupo: o dinheiro da aplicação nova
        // não está nele. Aplicação ou resgate de antes do nascimento, sem aplicação nova, fica na data dele, antes do saldo
        // inicial que já o contém (revisão do E6b, rodada 2, B1).
        var nova = opcao != ResolucaoDoItem.Aporte ? null
            : (await db.ItensAConferir.Where(i => i.ContaId == destino.Id && i.Tipo == TipoDeItemAConferir.AplicacaoNova && i.Estado == "ABERTO"
                                                  && i.ValorCentavos == -linha.ValorCentavos).ToListAsync(ct))
              // Débito de antes do nascimento do grupo pode ser de uma aplicação que já está no saldo inicial: só fecha a
              // aplicação nova que aparece logo depois dele (o atraso do banco), não uma de semanas depois (rodada 3, B2).
              .Where(i => linha.Data >= i.Data.AddDays(linha.Data < destino.SaldoInicialEm ? -DiasDoOutroLado : -DiasDoAporteAnterior)
                          && linha.Data <= i.Data.AddDays(DiasDoOutroLado))
              .OrderBy(i => Math.Abs(i.Data.DayNumber - linha.Data.DayNumber)).FirstOrDefault();
        var ladoNoGrupo = await pareamento.CriarParManualAsync(linha, destino, ct, nova is null ? null : destino.SaldoInicialEm);
        await db.SaveChangesAsync(ct); // a perna antes do item que aponta para ela (FK transacao_id)
        if (nova is not null)
        {
            nova.VincularLinha(ladoNoGrupo.Id);
            nova.Resolver(ResolucaoDoItem.PareadoAutomaticamente);
        }
        return null;
    }

    /// <summary>
    /// D24, Q1: a aplicação nova veio de um aporte. Da conta escolhida (ligada), o débito do mesmo valor que veio do banco,
    /// único, até 5 dias, ainda não decidido, vira o par com o lado que o sistema cria no grupo; o item dele fecha junto.
    /// Sem o débito: 409 (ele vem na próxima sincronização). Conta manual: o sistema cria as duas pernas.
    /// </summary>
    private async Task<ResultadoDeLancamento?> AportarAplicacaoNovaAsync(ItemAConferir item, Guid? contaId, CancellationToken ct)
    {
        if (contaId is not { } origemId) return Invalido("contaId", "Escolha a conta de onde saiu o aporte.");
        var origem = await contas.ObterAsync(origemId, ct);
        if (origem is null || origem.Arquivada) return Invalido("contaId", "Conta não encontrada.");
        if (origem.Id == item.ContaId) return Invalido("contaId", "Escolha outra conta.");
        var grupo = await contas.ObterAsync(item.ContaId, ct);
        if (grupo is null) return new ResultadoDeLancamento.Recusado("Este lançamento já não está disponível. Atualize a página.", 409);

        await TravaDeConta.TomarAsync(db, [item.ContaId, origem.Id], ct);
        if (!origem.Ligada)
        {
            var perna = pareamento.CriarAporteManual(item.CasalId, origem, grupo, item.ValorCentavos, item.Data, item.Id);
            await db.SaveChangesAsync(ct); // a perna antes do item que aponta para ela (FK transacao_id)
            item.VincularLinha(perna.Id);
            return null;
        }
        var debitos = await db.Transacoes
            .Where(t => t.ContaId == origem.Id && t.Origem == OrigemDaTransacao.OpenFinance && t.Natureza != NaturezaDaTransacao.Transferencia
                        && t.Parcela == null && t.Confirmacao == ConfirmacaoDaTransacao.Confirmada && t.ValorCentavos == -item.ValorCentavos
                        && t.Data >= item.Data.AddDays(-DiasDoOutroLado) && t.Data <= item.Data.AddDays(DiasDoOutroLado))
            .ToListAsync(ct);
        var ids = debitos.Select(t => t.Id).ToList();
        var decididas = await db.ItensAConferir.AsNoTracking()
            .Where(i => i.TransacaoId != null && ids.Contains(i.TransacaoId.Value) && i.Estado == "RESOLVIDO"
                        && (i.Resolucao == ResolucaoDoItem.Gasto || i.Resolucao == ResolucaoDoItem.Receita))
            .Select(i => i.TransacaoId!.Value).ToListAsync(ct);
        debitos = debitos.Where(t => (t.Revisao == RevisaoDaTransacao.ARevisar || CategoriasDoBanco.ReconhecidoNaProximaEtapa(t.CategoriaExterna))
                                     && !decididas.Contains(t.Id)).ToList();
        switch (debitos)
        {
            case [var debito]:
                var lado = await pareamento.CriarParManualAsync(debito, grupo, ct, grupo.SaldoInicialEm);
                await db.SaveChangesAsync(ct); // a perna antes do item que aponta para ela (FK transacao_id)
                item.VincularLinha(lado.Id);
                foreach (var doDebito in await db.ItensAConferir.Where(i => i.TransacaoId == debito.Id && i.Estado == "ABERTO").ToListAsync(ct))
                    doDebito.Resolver(ResolucaoDoItem.PareadoAutomaticamente);
                return null;
            case [_, _, ..]:
                return new ResultadoDeLancamento.Recusado(TituloOutroLadoAmbiguo, 409);
        }
        // Revisão do E6b, B4 (rodada 2, B2: só depois do débito ainda não decidido): sem débito novo, o aporte dessa conta que
        // já entrou no grupo (resolvido antes de a aplicação aparecer, até 30 dias antes, o mais próximo da data dela) é o
        // dinheiro da aplicação nova; nada é lançado, e a perna fica presa a este item, para nenhuma outra aplicação nova usar.
        var usadas = await db.ItensAConferir.AsNoTracking()
            .Where(i => i.Tipo == TipoDeItemAConferir.AplicacaoNova && i.TransacaoId != null).Select(i => i.TransacaoId!.Value).ToListAsync(ct);
        var jaNoGrupo = (await db.Transacoes
                .Where(t => t.ContaId == item.ContaId && t.Natureza == NaturezaDaTransacao.Transferencia && t.ValorCentavos == item.ValorCentavos
                            && t.GrupoId != null && t.Data >= item.Data.AddDays(-DiasDoAporteAnterior) && t.Data <= item.Data
                            && db.Transacoes.Any(o => o.GrupoId == t.GrupoId && o.ContaId == origem.Id))
                .ToListAsync(ct))
            .Where(t => !usadas.Contains(t.Id)).OrderByDescending(t => t.Data).FirstOrDefault();
        if (jaNoGrupo is null) return new ResultadoDeLancamento.Recusado(TituloSemDebitoDoAporte, 409);
        // A aplicação nova prova que esse dinheiro não está no saldo inicial: a perna do sistema vai, no mínimo, para ele
        // (antes, um aporte de antes do nascimento resolvido primeiro ficava fora do saldo e virava rendimento; rodada 3, B1).
        if (jaNoGrupo.Origem == OrigemDaTransacao.Sistema) jaNoGrupo.LevarAoSaldoInicial(grupo.SaldoInicialEm);
        item.VincularLinha(jaNoGrupo.Id);
        return null;
    }

    /// <summary>D24, Q3/Q4: "é rendimento": a diferença acumulada vira receita "Rendimentos" do sistema (rendimento-acumulado:conta).</summary>
    private async Task<ResultadoDeLancamento?> LancarRendimentoAcumuladoAsync(Guid casalId, ItemAConferir item, CancellationToken ct)
    {
        if (item.ValorCentavos <= 0) return Invalido("opcao", "Escolha uma das opções deste item.");
        await TravaDeConta.TomarAsync(db, [item.ContaId], ct);
        var chave = $"rendimento-acumulado:{item.ContaId:D}";
        if (await db.Transacoes.AnyAsync(t => t.Origem == OrigemDaTransacao.Sistema && t.IdExterno == chave, ct)) return null;
        var rendimentos = await db.Categorias.AsNoTracking().Where(c => c.Papel == PapelDeCategoria.Rendimentos).Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException("O casal não tem a categoria de rendimentos.");
        db.Transacoes.Add(Transacao.CriarDoSistema(casalId, item.ContaId, rendimentos, item.Data, item.ValorCentavos, NaturezaDaTransacao.Receita,
            "Rendimento até a primeira leitura", chave, null, null, cofre));
        return null;
    }

    /// <summary>IR/IOF ou taxa (decisão 4): despesa do sistema na categoria escolhida, ajuste-investimento:conta:dia.</summary>
    private async Task<ResultadoDeLancamento?> LancarAjusteAsync(Guid casalId, ItemAConferir item, Guid? categoriaId, CancellationToken ct)
    {
        if (categoriaId is not { } id) return Invalido("categoriaId", "Escolha a categoria.");
        await TravaDeConta.TomarAsync(db, [item.ContaId], ct);
        // O rendimento atualiza a diferença aberta só na trava da conta: relida aqui, o ajuste usa o valor e o dia de agora (nota 7).
        await db.Entry(item).ReloadAsync(ct);
        if (!item.Aberto) return new ResultadoDeLancamento.Recusado(TituloJaResolvido, 409);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('lancamentos.categoria:' || {id}::text, 0))", ct);
        var categoria = await db.Categorias.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (categoria is null) return Invalido("categoriaId", "Categoria não encontrada.");
        if (categoria.Arquivada) return new ResultadoDeLancamento.Recusado(Revisao.TituloCategoriaArquivada, 400);
        if (categoria.Tipo != TipoDeCategoria.Despesa) return Invalido("categoriaId", "Escolha uma categoria de despesa.");

        var chave = $"ajuste-investimento:{item.ContaId:D}:{item.Data:yyyy-MM-dd}";
        var existente = await db.Transacoes.FirstOrDefaultAsync(t => t.Origem == OrigemDaTransacao.Sistema && t.IdExterno == chave, ct);
        if (existente is not null)
        {
            // Revisão da E6, achado 2: outro item do mesmo dia soma, nunca substitui. Uma categoria só por ajuste do dia.
            if (existente.CategoriaId != id)
            {
                var nome = await db.Categorias.AsNoTracking().Where(c => c.Id == existente.CategoriaId).Select(c => c.Nome).FirstOrDefaultAsync(ct);
                return new ResultadoDeLancamento.Recusado(TituloAjusteEmOutraCategoria(nome ?? "outra categoria"), 409);
            }
            existente.SomarAoAjuste(item.ValorCentavos);
        }
        else db.Transacoes.Add(Transacao.CriarDoSistema(casalId, item.ContaId, id, item.Data, item.ValorCentavos, NaturezaDaTransacao.Despesa,
            "IR, IOF ou taxa do investimento", chave, null, null, cofre));
        return null;
    }

    private static ResultadoDeLancamento.Invalido Invalido(string campo, string mensagem) =>
        new(new Dictionary<string, string[]> { [campo] = [mensagem] });
}
