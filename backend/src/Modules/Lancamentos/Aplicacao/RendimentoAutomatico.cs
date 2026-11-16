using GestorFinanceiro.Modules.Contas.Contracts;
using GestorFinanceiro.Modules.Lancamentos.Contracts;
using GestorFinanceiro.Modules.Lancamentos.Dominio;
using GestorFinanceiro.Modules.Lancamentos.Infra;
using GestorFinanceiro.SharedKernel.Aplicacao;
using GestorFinanceiro.SharedKernel.Seguranca;
using Microsoft.EntityFrameworkCore;

namespace GestorFinanceiro.Modules.Lancamentos.Aplicacao;

/// <summary>
/// Rendimento automático do grupo de investimento (Fase 2, Tarefa 6.3, D12). Sob a trava da conta (ChaveDeTrava.Conta, a
/// mesma da correção do saldo inicial da D22 no Contas), o saldo do sistema é lido e a diferença para o banco decide:
/// positiva vira receita "Rendimentos" do sistema (somada no dia), negativa vai para "A conferir" e nunca vira rendimento
/// (pode ser IR/IOF, taxa ou sobra da D22). Nada pessoal em log.
/// </summary>
internal sealed class RendimentoAutomatico(LancamentosDbContext db, IUsuarioAtual atual, IConsultaDeContas contas, ConsultaDeSaldosPorConta saldos,
    ServicoDeCategorias categorias, ICofre cofre)
{
    internal const string DescricaoDoRendimento = "Rendimento do dia";

    internal static string ChaveDoRendimento(Guid conta, DateOnly dia) => $"rendimento:{conta:D}:{dia:yyyy-MM-dd}";

    public async Task RegistrarAsync(Guid contaId, DateOnly dia, long saldoDoBanco, CancellationToken ct)
    {
        var casalId = atual.CasalId ?? throw new InvalidOperationException("Rendimento sem casal.");
        // A categoria "Rendimentos" nasce com as padrão; o casal pode ainda não ter aberto a tela de categorias.
        await categorias.GarantirPadraoAsync(casalId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await TravaDeConta.TomarAsync(db, [contaId], ct);
            var conta = await contas.ObterAsync(contaId, ct);
            if (conta is not { Ligada: true }) throw new InvalidOperationException("Rendimento só em conta ligada do casal.");

            var sistema = (await saldos.SaldosAsync([conta], dia, ct))[conta.Id];
            var diferenca = saldoDoBanco - sistema;
            // D24, Q2: a diferença negativa aberta é recalculada a cada leitura; voltou a >= 0, fecha sozinha, sem lançamento
            // (a auditoria do banco grava), e nunca fica com o valor velho.
            if (diferenca >= 0)
                foreach (var aberta in await db.ItensAConferir.Where(i => i.ContaId == conta.Id && i.Tipo == TipoDeItemAConferir.DiferencaNegativa
                                                                       && i.Estado == "ABERTO").ToListAsync(ct))
                    aberta.Resolver(ResolucaoDoItem.ResolvidoPeloBanco);
            if (diferenca > 0) await LancarRendimentoAsync(casalId, conta.Id, dia, diferenca, ct);
            else if (diferenca < 0) await AbrirDiferencaAsync(casalId, conta.Id, dia, diferenca, ct);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task LancarRendimentoAsync(Guid casalId, Guid contaId, DateOnly dia, long diferenca, CancellationToken ct)
    {
        var chave = ChaveDoRendimento(contaId, dia);
        var existente = await db.Transacoes.FirstOrDefaultAsync(t => t.Origem == OrigemDaTransacao.Sistema && t.IdExterno == chave, ct);
        if (existente is not null)
        {
            existente.SomarAoRendimento(diferenca);
            return;
        }
        var rendimentos = await db.Categorias.AsNoTracking().Where(c => c.Papel == PapelDeCategoria.Rendimentos).Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException("O casal não tem a categoria de rendimentos.");
        var rendimento = Transacao.CriarDoSistema(casalId, contaId, rendimentos, dia, diferenca, NaturezaDaTransacao.Receita, DescricaoDoRendimento,
            chave, null, null, cofre);
        db.Transacoes.Add(rendimento);
    }

    /// <summary>Enquanto houver uma diferença negativa aberta na conta, ela acompanha a última leitura (não abre outra).</summary>
    private async Task AbrirDiferencaAsync(Guid casalId, Guid contaId, DateOnly dia, long diferenca, CancellationToken ct)
    {
        var aberta = await db.ItensAConferir.FirstOrDefaultAsync(
            i => i.ContaId == contaId && i.Tipo == TipoDeItemAConferir.DiferencaNegativa && i.Estado == "ABERTO", ct);
        if (aberta is not null)
        {
            aberta.Atualizar(diferenca, dia);
            return;
        }
        // A do dia já foi resolvida (revisão da E6, achado 3): a nova ganha outra chave, nunca reabre a resolvida.
        var doDia = ItemAConferir.ChaveDiferenca(contaId, dia);
        var jaUsadas = await db.ItensAConferir.CountAsync(i => i.Chave == doDia || i.Chave.StartsWith(doDia + ":"), ct);
        db.ItensAConferir.Add(ItemAConferir.Criar(casalId, TipoDeItemAConferir.DiferencaNegativa, ItemAConferir.ChaveDiferenca(contaId, dia, jaUsadas + 1),
            contaId, null, diferenca, dia));
    }

    /// <summary>D24, Q3/Q4: a diferença acumulada do grupo na primeira leitura da E6, uma vez só (pela chave).</summary>
    public async Task AbrirDiferencaAcumuladaAsync(Guid contaId, DateOnly dia, long diferenca, long saldoInicialAlvo, CancellationToken ct)
    {
        var casalId = atual.CasalId ?? throw new InvalidOperationException("Diferença sem casal.");
        var chave = ItemAConferir.ChaveAcumulada(contaId);
        if (await db.ItensAConferir.AnyAsync(i => i.Chave == chave, ct)) return;
        db.ItensAConferir.Add(ItemAConferir.CriarDiferencaAcumulada(casalId, contaId, dia, diferenca, saldoInicialAlvo));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>D24, Q1: aplicação que entrou no grupo depois do nascimento, com o primeiro valor: é aporte, vai para "A conferir".</summary>
    public async Task AbrirAplicacaoNovaAsync(Guid contaId, Guid aplicacao, DateOnly dia, long valor, CancellationToken ct)
    {
        var casalId = atual.CasalId ?? throw new InvalidOperationException("Aplicação sem casal.");
        var chave = ItemAConferir.ChaveAplicacaoNova(aplicacao);
        if (await db.ItensAConferir.AnyAsync(i => i.Chave == chave, ct)) return;
        db.ItensAConferir.Add(ItemAConferir.Criar(casalId, TipoDeItemAConferir.AplicacaoNova, chave, contaId, null, valor, dia));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>O grupo espera (nem ajuste nem rendimento) com a diferença acumulada ou uma aplicação nova em aberto.</summary>
    public Task<bool> GrupoEsperaAsync(Guid contaId, CancellationToken ct) =>
        db.ItensAConferir.AnyAsync(i => i.ContaId == contaId && i.Estado == "ABERTO"
                                        && (i.Tipo == TipoDeItemAConferir.DiferencaAcumulada || i.Tipo == TipoDeItemAConferir.AplicacaoNova), ct);

    public Task<bool> TemMovimentoAConferirAsync(IReadOnlyCollection<Guid> contasIds, CancellationToken ct)
    {
        var ids = contasIds.ToList();
        return db.ItensAConferir.AnyAsync(i => i.Tipo == TipoDeItemAConferir.AporteOuResgate && i.Estado == "ABERTO" && ids.Contains(i.ContaId), ct);
    }
}
