using GestorFinanceiro.SharedKernel.Dominio;

namespace GestorFinanceiro.Modules.Lancamentos.Dominio;

/// <summary>Tipos de item da caixa "A conferir" (coluna <c>tipo</c>).</summary>
internal static class TipoDeItemAConferir
{
    public const string TransferenciaSemPar = "TRANSFERENCIA_SEM_PAR";
    public const string PendenteSumiu = "PENDENTE_SUMIU";
    public const string PendenteSemPar = "PENDENTE_SEM_PAR";
    public const string AporteOuResgate = "APORTE_OU_RESGATE";
    public const string DiferencaNegativa = "DIFERENCA_NEGATIVA";
    /// <summary>A diferença do grupo na primeira leitura da E6, uma vez só (D24, Q3/Q4).</summary>
    public const string DiferencaAcumulada = "DIFERENCA_ACUMULADA";
    /// <summary>Aplicação que entrou no grupo depois do nascimento: é aporte (D24, Q1).</summary>
    public const string AplicacaoNova = "APLICACAO_NOVA";
}

/// <summary>Resoluções (coluna <c>resolucao</c>). "Deixar para depois" não resolve: o item continua aberto.</summary>
internal static class ResolucaoDoItem
{
    public const string Transferencia = "TRANSFERENCIA";
    public const string Gasto = "GASTO";
    public const string Receita = "RECEITA";
    public const string Aporte = "APORTE";
    public const string Resgate = "RESGATE";
    public const string IrIofTaxa = "IR_IOF_TAXA";
    public const string Ciente = "CIENTE";
    public const string PareadoAutomaticamente = "PAREADO_AUTOMATICAMENTE";
    /// <summary>A diferença negativa voltou a ser >= 0 no banco: fecha sozinha, sem lançamento (D24, Q2).</summary>
    public const string ResolvidoPeloBanco = "RESOLVIDO_PELO_BANCO";
    public const string Rendimento = "RENDIMENTO";
    public const string AjustarSaldoInicial = "AJUSTAR_SALDO_INICIAL";
    public const string DeixarParaDepois = "DEIXAR_PARA_DEPOIS";
}

/// <summary>
/// Um item da caixa "A conferir" (Fase 2, D11, Tarefa 6.1): o que o sistema não decidiu sozinho. Criado ou atualizado pela
/// chave (idempotente); resolvido, fica RESOLVIDO com a resolução. Nunca é apagado (nada é descartado).
/// </summary>
internal sealed class ItemAConferir : Entidade, ICasalScoped
{
    public Guid CasalId { get; private set; }
    public string Tipo { get; private set; } = TipoDeItemAConferir.TransferenciaSemPar;
    public string Chave { get; private set; } = string.Empty;
    public Guid ContaId { get; private set; }
    public Guid? TransacaoId { get; private set; }
    public long ValorCentavos { get; private set; }
    public DateOnly Data { get; private set; }
    public string Estado { get; private set; } = "ABERTO";
    public string? Resolucao { get; private set; }
    /// <summary>Só na diferença acumulada: o saldo inicial absoluto do grupo se o casal escolher ajustá-lo (idempotente).</summary>
    public long? SaldoInicialAlvoCentavos { get; private set; }

    private ItemAConferir() { }

    public bool Aberto => Estado == "ABERTO";

    public static ItemAConferir Criar(Guid casalId, string tipo, string chave, Guid contaId, Guid? transacaoId, long valorCentavos, DateOnly data) =>
        new() { CasalId = casalId, Tipo = tipo, Chave = chave, ContaId = contaId, TransacaoId = transacaoId, ValorCentavos = valorCentavos, Data = data };

    /// <summary>A diferença acumulada da primeira leitura da E6 (D24, Q3/Q4), com o saldo inicial que o ajuste daria.</summary>
    public static ItemAConferir CriarDiferencaAcumulada(Guid casalId, Guid contaId, DateOnly dia, long diferenca, long saldoInicialAlvo) =>
        new()
        {
            CasalId = casalId, Tipo = TipoDeItemAConferir.DiferencaAcumulada, Chave = ChaveAcumulada(contaId), ContaId = contaId,
            ValorCentavos = diferenca, Data = dia, SaldoInicialAlvoCentavos = saldoInicialAlvo,
        };

    /// <summary>A diferença negativa aberta acompanha a última leitura (valor e data), em vez de abrir outro item.</summary>
    public void Atualizar(long valorCentavos, DateOnly data)
    {
        if (!Aberto) throw new InvalidOperationException("Item resolvido não muda.");
        ValorCentavos = valorCentavos;
        Data = data;
    }

    /// <summary>A linha que resolveu o item (a perna do grupo que veio do aporte da aplicação nova), para nenhuma outra a usar.</summary>
    public void VincularLinha(Guid transacaoId)
    {
        if (!Aberto) throw new InvalidOperationException("Item resolvido não muda.");
        TransacaoId = transacaoId;
    }

    public void Resolver(string resolucao)
    {
        if (!Aberto) throw new InvalidOperationException("Item já resolvido.");
        if (resolucao == ResolucaoDoItem.DeixarParaDepois) throw new ArgumentException("Deixar para depois não resolve.", nameof(resolucao));
        Estado = "RESOLVIDO";
        Resolucao = resolucao;
    }

    public static string ChavePendenteSumiu(Guid transacao) => $"pendente-sumiu:{transacao:D}";
    public static string ChavePendenteSemPar(Guid transacao) => $"pendente-sem-par:{transacao:D}";
    public static string ChaveSemPar(Guid transacao) => $"sem-par:{transacao:D}";
    public static string ChaveMovimento(Guid transacao) => $"movimento:{transacao:D}";
    public static string ChaveAcumulada(Guid conta) => $"acumulada:{conta:D}";
    public static string ChaveAplicacaoNova(Guid aplicacao) => $"aplicacao-nova:{aplicacao:D}";
    /// <summary>A primeira diferença do dia é diferenca:conta:dia; outra no mesmo dia, depois de resolvida a primeira, ganha :2, :3...</summary>
    public static string ChaveDiferenca(Guid conta, DateOnly dia, int vez = 1) =>
        vez == 1 ? $"diferenca:{conta:D}:{dia:yyyy-MM-dd}" : $"diferenca:{conta:D}:{dia:yyyy-MM-dd}:{vez}";
}
