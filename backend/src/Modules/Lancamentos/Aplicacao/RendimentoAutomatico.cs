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

    public async Task<long> DiferencaNegativaAbertaAsync(Guid contaId, CancellationToken ct) =>
        await db.ItensAConferir.AsNoTracking()
            .Where(i => i.ContaId == contaId && i.Tipo == TipoDeItemAConferir.DiferencaNegativa && i.Estado == "ABERTO")
            .Select(i => (long?)i.ValorCentavos).FirstOrDefaultAsync(ct) ?? 0;

    public Task<bool> TemMovimentoAConferirAsync(IReadOnlyCollection<Guid> contasIds, CancellationToken ct)
    {
        var ids = contasIds.ToList();
        return db.ItensAConferir.AnyAsync(i => i.Tipo == TipoDeItemAConferir.AporteOuResgate && i.Estado == "ABERTO" && ids.Contains(i.ContaId), ct);
    }
}
