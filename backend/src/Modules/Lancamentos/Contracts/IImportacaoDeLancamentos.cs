namespace GestorFinanceiro.Modules.Lancamentos.Contracts;

/// <summary>Uma transação do banco, já no formato do sistema (Fase 2, Tarefa 4.3).</summary>
/// <param name="IdExterno">Id da transação na Pluggy, em claro (D7): a chave natural (OPEN_FINANCE, id).</param>
/// <param name="Data">Dia em São Paulo do instante que o banco mandou.</param>
/// <param name="ValorCentavos">Já no sinal do sistema (negativo = saída ou gasto; decisão 10). Zero é ignorado.</param>
/// <param name="Descricao">Nula ou vazia vira "(sem descrição)".</param>
/// <param name="AConfirmar">PENDING no banco.</param>
/// <param name="CategoriaExterna">Código da categoria da Pluggy (só guardado; as etapas 5 e 6 usam).</param>
/// <param name="FaturaIdExterno">billId da Pluggy, só para conferência; a fatura é a do calendário do sistema (D2).</param>
/// <param name="NomeDaCategoriaExterna">
/// Nome da categoria da Pluggy (ex.: "Groceries"), para o botão "sempre que o banco disser &lt;categoria&gt;" (etapa 5).
/// Genérico, não é dado pessoal.
/// </param>
public sealed record LancamentoImportado(string IdExterno, DateOnly Data, long ValorCentavos, string? Descricao,
    bool AConfirmar, int? Parcela, int? Parcelas, string? CategoriaExterna, string? FaturaIdExterno, string? NomeDaCategoriaExterna = null)
{
    // Descrição e valor não vão para log nem para ToString (regra 5).
    public override string ToString() => "LancamentoImportado { }";
}

/// <param name="Criados">Linhas novas, todas "a revisar".</param>
/// <param name="Atualizados">Linhas que já existiam e mudaram (data, valor, confirmação, parcela ou, se "a revisar", descrição).</param>
/// <param name="Ignorados">Valor zero, ou chave de uma linha apagada pelo casal ou promovida (que não é recriada).</param>
/// <param name="ApagadosPeloBanco">
/// Confirmadas da janela que o banco deixou de mandar pela segunda sincronização seguida (D19): soft delete, motivo ausência.
/// </param>
/// <param name="PendentesPromovidas">Pendentes que sumiram e tinham uma definitiva única: ela herdou a revisão.</param>
/// <param name="PendentesSemPar">Pendentes que sumiram sem definitiva única: ficam como estão.</param>
/// <param name="Restaurados">Apagadas por ausência que o banco mandou de novo: voltam, com a revisão do casal (D19).</param>
public sealed record ResumoDaImportacao(int Criados, int Atualizados, int Ignorados, int ApagadosPeloBanco, int PendentesPromovidas,
    int PendentesSemPar, int Restaurados = 0);

/// <summary>
/// Importação do banco para o Lancamentos (Fase 2, D6, D17): "criar ou atualizar pela chave natural", idempotente.
/// </summary>
public interface IImportacaoDeLancamentos
{
    /// <summary>
    /// Cria ou atualiza pela chave (OPEN_FINANCE, IdExterno), numa transação, sob a trava do casal e da conta. A conta tem de
    /// ser do casal e ligada. Janela: as transações OPEN_FINANCE da conta com data a partir de <paramref name="desde"/> que
    /// não vieram no lote são tratadas como apagadas pelo banco (confirmadas → soft delete) ou como pendentes a promover (a
    /// confirmar → par único na definitiva). Qualquer linha inválida desfaz o lote inteiro.
    /// </summary>
    /// <param name="apagarAusentes">
    /// Obrigatório, para quem chama decidir: verdadeiro só quando o lote é completo (o item está atualizado no banco). Falso quando o banco pode ter mandado um lote incompleto (item ainda atualizando, por exemplo): nada some por ausência;
    /// o resto (criar, atualizar, promover pendente com par) segue. Lote vazio com a janela cheia também nunca apaga.
    /// </param>
    /// <exception cref="InvalidOperationException">A conta não existe no casal ou não é ligada.</exception>
    /// <exception cref="ArgumentException">Uma linha do lote é inválida (nada foi gravado).</exception>
    Task<ResumoDaImportacao> ImportarAsync(Guid contaId, DateOnly desde, IReadOnlyList<LancamentoImportado> lote, bool apagarAusentes,
        CancellationToken ct);

    /// <summary>
    /// Reconhecimento (Tarefa 6.2), depois de importar: entre as contas ligadas do casal (de qualquer item), pareia como
    /// transferência a saída e a entrada do mesmo valor, até 1 dia útil, com par único (pagamento de fatura: corrente para o
    /// cartão). Pagamento de fatura e mesma titularidade sem par único vão para "A conferir" (sem par, só depois de 2 dias
    /// úteis); aplicação e resgate na corrente também (D12). Item sem par que ganha par é resolvido sozinho.
    /// </summary>
    Task ReconhecerMovimentosAsync(DateOnly desde, CancellationToken ct);

    /// <summary>
    /// Rendimento automático do grupo (Tarefa 6.3, D12): diferença = saldo do banco − saldo do sistema no dia. Positiva vira
    /// receita "Rendimentos" do sistema (rendimento:conta:dia, somada se já existe no dia); negativa vai para "A conferir"
    /// (diferenca:conta:dia em que abriu, atualizada enquanto aberta) e nunca vira rendimento. Sob a trava da conta.
    /// </summary>
    Task RegistrarSaldoDoBancoAsync(Guid contaId, DateOnly dia, long saldoDoBancoCentavos, CancellationToken ct);

    /// <summary>Há aplicação ou resgate aberto em "A conferir" numa dessas contas (segura o rendimento, decisão 3).</summary>
    Task<bool> TemMovimentoAConferirAsync(IReadOnlyCollection<Guid> contasIds, CancellationToken ct);

    /// <summary>
    /// D24, Q3/Q4: a diferença acumulada do grupo na primeira leitura da E6 vai uma vez para "A conferir" ("Diferença até
    /// DD/MM"), com o saldo inicial absoluto que "ajustar o saldo inicial" daria. Repetir não abre outro.
    /// </summary>
    Task AbrirDiferencaAcumuladaAsync(Guid contaId, DateOnly dia, long diferencaCentavos, long saldoInicialAlvoCentavos, CancellationToken ct);

    /// <summary>D24, Q1: aplicação que entrou no grupo depois do nascimento, com o primeiro valor: vai para "A conferir" como aporte.</summary>
    Task AbrirAplicacaoNovaAsync(Guid contaId, Guid aplicacaoId, DateOnly dia, long valorCentavos, CancellationToken ct);

    /// <summary>O grupo espera (nem ajuste da D21 nem rendimento) com a diferença acumulada ou uma aplicação nova em aberto.</summary>
    Task<bool> GrupoEsperaAsync(Guid contaId, CancellationToken ct);
}
