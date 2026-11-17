using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GestorFinanceiro.IntegrationTests.Infra;
using GestorFinanceiro.Modules.Identidade.Contracts;
using GestorFinanceiro.Modules.Integracoes.Pluggy;
using GestorFinanceiro.UnitTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace GestorFinanceiro.IntegrationTests;

/// <summary>
/// Fase 2, Tarefa 4.5: sincronização de um item (histórico de 2026, saldo inicial, conferência de saldo e de fatura,
/// aplicação nova e reconciliação de conta ligada órfã, D18). Só a Pluggy falsa e dados sintéticos, no formato medido em
/// 11/11: na corrente o sinal da Pluggy é o do sistema; no cartão a compra vem positiva (DEBIT) e o pagamento negativo
/// (CREDIT); pendente sem billId. Relógio em 05/11/2026.
/// </summary>
[Collection("postgres")]
public class SincronizacaoTests(PostgresFixture pg)
{
    private const string IdSlot1 = "id-sintetico-do-slot-1";
    private const string IdSlot2 = "id-sintetico-do-slot-2";

    private static readonly ContaPluggy Corrente =
        new("conta-sintetica-1", "BANK", "CHECKING_ACCOUNT", "Conta Corrente", null, "0001/12345-6", 150_000, null, null, null);

    private static readonly ContaPluggy Cartao =
        new("cartao-sintetico-1", "CREDIT", "CREDIT_CARD", "Cartão Platinum", null, null, 80_000, 500_000, "ANA TESTE", "4821");

    private sealed record Ctx(ApiDeTeste Api, BancoDeTeste Banco, ClientePluggyFalso Pluggy, RelogioFixo Relogio, HttpClient Ana,
        HttpClient Bruno, Guid AnaId, string Pasta) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Api.DisposeAsync();
            Directory.Delete(Pasta, recursive: true);
        }
    }

    private async Task<Ctx> IniciarAsync(Action<IServiceCollection>? mais = null)
    {
        var pasta = Directory.CreateTempSubdirectory("gf-pluggy-").FullName;
        await File.WriteAllTextAsync(Path.Combine(pasta, "pluggy_1_client_id"), IdSlot1);
        await File.WriteAllTextAsync(Path.Combine(pasta, "pluggy_1_client_secret"), "segredo-sintetico-do-slot-1");
        await File.WriteAllTextAsync(Path.Combine(pasta, "pluggy_2_client_id"), IdSlot2);
        await File.WriteAllTextAsync(Path.Combine(pasta, "pluggy_2_client_secret"), "segredo-sintetico-do-slot-2");

        var pluggy = new ClientePluggyFalso();
        var relogio = new RelogioFixo();
        var banco = await pg.NovoBancoAsync();
        var api = new ApiDeTeste(banco, relogio: relogio, servicos: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IClientePluggy>(pluggy));
            s.Configure<OpcoesDaPluggy>(o => o.PastaDeSegredos = pasta);
            mais?.Invoke(s);
        });
        var pedido = new CadastroDoCasalDto(
            api.CodigoInstalacao, "Família Teste",
            new ConjugeNovoDto("Ana Teste", CpfSintetico.Gerar(1), "senha-da-ana-123"),
            new ConjugeNovoDto("Bruno Teste", CpfSintetico.Gerar(2), "senha-do-bruno-1"));
        Assert.Equal(HttpStatusCode.Created, (await api.CreateClient().PostAsJsonAsync("/api/v1/casal", pedido)).StatusCode);
        var ana = await EscalarAsync<Guid>(banco, "SELECT id FROM identidade.usuarios WHERE nome_completo = 'Ana Teste'");
        var bruno = await EscalarAsync<Guid>(banco, "SELECT id FROM identidade.usuarios WHERE nome_completo = 'Bruno Teste'");
        return new Ctx(api, banco, pluggy, relogio, await api.ClienteLogadoAsync(ana), await api.ClienteLogadoAsync(bruno), ana, pasta);
    }

    private static async Task ExecutarAsync(BancoDeTeste banco, string sql)
    {
        await using var db = new NpgsqlConnection(banco.ConexaoSuperusuario);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, db);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> EscalarAsync<T>(BancoDeTeste banco, string sql)
    {
        await using var db = new NpgsqlConnection(banco.ConexaoSuperusuario);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, db);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task EsperarAsync(Task<HttpResponseMessage> chamada, HttpStatusCode esperado)
    {
        var r = await chamada;
        Assert.True(r.StatusCode == esperado, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
    }

    /// <summary>Conexão da Ana com o item, as contas no banco falso e o nascimento delas (CRIAR); devolve o id do item.</summary>
    private static async Task<(Guid Item, string ItemPluggy)> NascerAsync(Ctx c, params ContaPluggy[] contas)
    {
        var itemPluggy = $"item-sintetico-{Guid.NewGuid():N}";
        c.Pluggy.Cadastrar(IdSlot1, itemPluggy);
        foreach (var conta in contas) c.Pluggy.CadastrarConta(itemPluggy, conta);
        var r = await c.Ana.PostAsJsonAsync("/api/v1/integracoes/conexoes", new { slot = 1, itemId = itemPluggy, codigoBanco = "341" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var item = (await JsonAsync(r)).GetProperty("items")[0].GetProperty("id").GetGuid();
        var confirmadas = contas.Select(k => new
        {
            idExterno = k.Id, acao = "CRIAR",
            apelido = k.Tipo == "CREDIT" ? "Itaú Cartão · Ana" : k.Subtipo == "SAVINGS_ACCOUNT" ? "Itaú Poupança · Ana" : "Itaú Corrente · Ana",
            titularUsuarioId = c.AnaId, diaFechamento = k.Tipo == "CREDIT" ? 3 : (int?)null, diaVencimento = k.Tipo == "CREDIT" ? 10 : (int?)null,
        }).ToArray();
        await EsperarAsync(c.Ana.PostAsJsonAsync($"/api/v1/integracoes/items/{item}/nascimento", new { contas = confirmadas, aplicacoes = Array.Empty<object>() }),
            HttpStatusCode.NoContent);
        return (item, itemPluggy);
    }

    private static Task<HttpResponseMessage> SincronizarAsync(HttpClient cliente, Guid item) =>
        cliente.PostAsync($"/api/v1/integracoes/items/{item}/sincronizacao", null);

    private static async Task<JsonElement> SincronizarOkAsync(Ctx c, Guid item, HttpClient? cliente = null)
    {
        var r = await SincronizarAsync(cliente ?? c.Ana, item);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return await JsonAsync(r);
    }

    private static TransacaoPluggy Tx(string id, string data, long valor, string tipo = "DEBIT", string status = "POSTED",
        string descricao = "COMPRA SINTETICA", string? fatura = null, int? parcela = null, int? parcelas = null, string categoria = "01010000") =>
        new(id, DateOnly.Parse(data, System.Globalization.CultureInfo.InvariantCulture), valor, tipo, status, descricao, categoria, "Compras",
            parcela, parcelas, fatura);

    private static Task<Guid> ContaAsync(Ctx c, string idExterno) =>
        EscalarAsync<Guid>(c.Banco, $"SELECT conta_id FROM integracoes.vinculos WHERE id_externo = '{idExterno}'");

    private static async Task<long> SaldoAsync(Ctx c, Guid conta, string em)
    {
        var saldos = await JsonAsync(await c.Ana.GetAsync($"/api/v1/saldos?em={em}"));
        return saldos.EnumerateArray().Single(s => s.GetProperty("contaId").GetGuid() == conta).GetProperty("saldoCentavos").GetInt64();
    }

    /// <summary>A conta como "Conexões" mostra, dentro do item.</summary>
    private static async Task<JsonElement> ContaNaTelaAsync(Ctx c, Guid item, Guid conta)
    {
        var conexoes = await JsonAsync(await c.Ana.GetAsync("/api/v1/integracoes/conexoes"));
        var i = conexoes.GetProperty("conexoes").EnumerateArray().SelectMany(x => x.GetProperty("items").EnumerateArray())
            .Single(x => x.GetProperty("id").GetGuid() == item);
        return i.GetProperty("contas").EnumerateArray().Single(x => x.GetProperty("contaId").GetGuid() == conta);
    }

    private static Task<long> LancamentosAsync(Ctx c, Guid conta) =>
        EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{conta}' AND NOT is_deleted");

    [Fact]
    public async Task Primeira_sincronizacao_importa_2026_e_calcula_saldo_inicial_que_fecha()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-salario", "2026-01-10", 500_000, "CREDIT", descricao: "SALARIO SINTETICO"));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aluguel", "2026-02-03", -120_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));

        var resumo = await SincronizarOkAsync(c, item);

        Assert.Equal(1, resumo.GetProperty("contasSincronizadas").GetInt32());
        Assert.Equal(0, resumo.GetProperty("contasComFalha").GetInt32());
        Assert.Equal(3, resumo.GetProperty("lancamentosNovos").GetInt32());
        Assert.Equal((Corrente.Id, new DateOnly(2026, 1, 1)), c.Pluggy.LeiturasDeTransacoes.Single());
        var conta = await ContaAsync(c, Corrente.Id);
        Assert.Equal(3L, await EscalarAsync<long>(c.Banco,
            $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{conta}' AND origem = 'OPEN_FINANCE' AND revisao = 'A_REVISAR'"));
        // Saldo do banco 1.500,00 − (5.000,00 − 1.200,00 − 300,00) = −2.000,00 em 01/01; hoje fecha com o banco.
        Assert.Equal("-200000|2026-01-01", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || saldo_inicial_em FROM contas.contas WHERE id = '{conta}'"));
        Assert.Equal(150_000, await SaldoAsync(c, conta, "2026-11-05"));
        Assert.Equal("2026-01-01|2026-11-05|0", await EscalarAsync<string>(c.Banco,
            $"SELECT historico_desde || '|' || importado_ate || '|' || diferencas_seguidas FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
        Assert.True(await EscalarAsync<bool>(c.Banco,
            $"SELECT ultima_sincronizacao_em IS NOT NULL AND ultima_tentativa_em IS NOT NULL FROM integracoes.items WHERE id = '{item}'"));
        var naTela = await ContaNaTelaAsync(c, item, conta);
        Assert.Equal("2026-01-01", naTela.GetProperty("historicoDesde").GetString());
        Assert.Equal(JsonValueKind.Null, naTela.GetProperty("diferencaCentavos").ValueKind);
    }

    [Fact]
    public async Task Sincronizar_de_novo_nao_duplica()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        await SincronizarOkAsync(c, item);

        var resumo = await SincronizarOkAsync(c, item);

        Assert.Equal(0, resumo.GetProperty("lancamentosNovos").GetInt32());
        Assert.Equal(1L, await LancamentosAsync(c, await ContaAsync(c, Corrente.Id)));
        Assert.Equal(150_000, await SaldoAsync(c, await ContaAsync(c, Corrente.Id), "2026-11-05"));
    }

    [Fact]
    public async Task Banco_com_menos_historico_grava_a_data_mais_antiga()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-1", "2026-03-15", -10_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-2", "2026-06-01", -20_000));

        await SincronizarOkAsync(c, item);

        var conta = await ContaAsync(c, Corrente.Id);
        Assert.Equal("2026-03-15", await EscalarAsync<string>(c.Banco,
            $"SELECT historico_desde::text FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
        Assert.Equal("180000|2026-03-15", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || saldo_inicial_em FROM contas.contas WHERE id = '{conta}'"));
        Assert.Equal("2026-03-15", (await ContaNaTelaAsync(c, item, conta)).GetProperty("historicoDesde").GetString());
    }

    [Fact]
    public async Task Diferenca_so_aparece_na_segunda_sincronizacao_seguida()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        await SincronizarOkAsync(c, item);
        var conta = await ContaAsync(c, Corrente.Id);

        // O banco passa a ter R$ 10,00 a mais, sem transação que explique.
        c.Pluggy.AtualizarConta(itemPluggy, Corrente with { SaldoCentavos = 151_000 });
        await SincronizarOkAsync(c, item);
        Assert.Equal(1, await EscalarAsync<short>(c.Banco, $"SELECT diferencas_seguidas FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
        Assert.Equal(JsonValueKind.Null, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").ValueKind);

        await SincronizarOkAsync(c, item);
        Assert.Equal(1_000, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").GetInt64());
        // Nada é ajustado.
        Assert.Equal(150_000, await SaldoAsync(c, conta, "2026-11-05"));

        c.Pluggy.AtualizarConta(itemPluggy, Corrente);
        await SincronizarOkAsync(c, item);
        Assert.Equal(0, await EscalarAsync<short>(c.Banco, $"SELECT diferencas_seguidas FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
        Assert.Equal(JsonValueKind.Null, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").ValueKind);
    }

    [Fact]
    public async Task Falha_num_vinculo_nao_desfaz_o_outro()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente, Cartao);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-cartao", "2026-11-02", 5_000));
        c.Pluggy.ContasComFalha[Cartao.Id] = true;

        var resumo = await SincronizarOkAsync(c, item);

        Assert.Equal(1, resumo.GetProperty("contasSincronizadas").GetInt32());
        Assert.Equal(1, resumo.GetProperty("contasComFalha").GetInt32());
        Assert.Equal(1L, await LancamentosAsync(c, await ContaAsync(c, Corrente.Id)));
        Assert.Equal(0L, await LancamentosAsync(c, await ContaAsync(c, Cartao.Id)));
        Assert.True(await EscalarAsync<bool>(c.Banco, $"SELECT importado_ate IS NULL FROM integracoes.vinculos WHERE id_externo = '{Cartao.Id}'"));
        Assert.True(await EscalarAsync<bool>(c.Banco,
            $"SELECT ultima_sincronizacao_em IS NULL AND ultima_tentativa_em IS NOT NULL FROM integracoes.items WHERE id = '{item}'"));

        // Volta: a próxima completa o cartão, sem duplicar a corrente.
        c.Pluggy.ContasComFalha.Clear();
        await SincronizarOkAsync(c, item);
        Assert.Equal(1L, await LancamentosAsync(c, await ContaAsync(c, Cartao.Id)));
        Assert.Equal(1L, await LancamentosAsync(c, await ContaAsync(c, Corrente.Id)));
    }

    [Fact]
    public async Task Sincronizacao_seguinte_usa_a_janela_de_10_dias()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(2);

        await SincronizarOkAsync(c, item);

        Assert.Equal([new DateOnly(2026, 1, 1), new DateOnly(2026, 10, 26)], c.Pluggy.LeiturasDeTransacoes.Select(l => l.Desde));
        Assert.Equal("2026-11-07", await EscalarAsync<string>(c.Banco,
            $"SELECT importado_ate::text FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
    }

    [Fact]
    public async Task Conta_arquivada_nao_sincroniza_e_mantem_o_historico()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-1", "2026-11-03", -30_000));
        await SincronizarOkAsync(c, item);
        var conta = await ContaAsync(c, Corrente.Id);
        await EscalarAsync<int>(c.Banco, $"UPDATE contas.contas SET arquivada = true WHERE id = '{conta}' RETURNING 1");
        c.Pluggy.RemoverTransacao(Corrente.Id, "tx-1");
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-2", "2026-11-20", -10_000));
        c.Relogio.Agora = c.Relogio.Agora.AddDays(20);
        var ana = await c.Api.ClienteLogadoAsync(c.AnaId); // a sessão de 20 dias atrás venceu

        var resumo = await SincronizarOkAsync(c, item, ana);

        Assert.Equal(0, resumo.GetProperty("contasSincronizadas").GetInt32());
        Assert.Single(c.Pluggy.LeiturasDeTransacoes);
        Assert.Equal(1L, await LancamentosAsync(c, conta));
        Assert.Equal("2026-11-05", await EscalarAsync<string>(c.Banco,
            $"SELECT importado_ate::text FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
    }

    [Fact]
    public async Task Desarquivar_importa_o_periodo_que_ficou_de_fora()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-janeiro", "2026-01-05", -1_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-1", "2026-11-03", -30_000));
        await SincronizarOkAsync(c, item);
        var conta = await ContaAsync(c, Corrente.Id);
        await EscalarAsync<int>(c.Banco, $"UPDATE contas.contas SET arquivada = true WHERE id = '{conta}' RETURNING 1");
        c.Relogio.Agora = c.Relogio.Agora.AddDays(30);
        var ana = await c.Api.ClienteLogadoAsync(c.AnaId); // a sessão de 30 dias atrás venceu
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-no-arquivo", "2026-11-20", -10_000));
        await SincronizarOkAsync(c, item, ana);
        await EscalarAsync<int>(c.Banco, $"UPDATE contas.contas SET arquivada = false WHERE id = '{conta}' RETURNING 1");

        await SincronizarOkAsync(c, item, ana);

        Assert.Equal(new DateOnly(2026, 10, 26), c.Pluggy.LeiturasDeTransacoes.Last().Desde);
        Assert.Equal(3L, await LancamentosAsync(c, conta));
        Assert.Equal("2026-12-05", await EscalarAsync<string>(c.Banco,
            $"SELECT importado_ate::text FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
    }

    [Fact]
    public async Task Fatura_do_banco_diferente_so_aparece_na_segunda_sincronizacao_e_nao_muda_a_fatura()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Cartao);
        c.Pluggy.CadastrarFatura(Cartao.Id, new FaturaPluggy("fatura-sintetica-abr", new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 3), 50_000));
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-1", "2026-03-20", 30_000, fatura: "fatura-sintetica-abr"));
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-2", "2026-03-25", 10_000, fatura: "fatura-sintetica-abr"));
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-janeiro", "2026-01-15", 1_000));
        // Pendente, sem billId: fora da conferência; entra "a confirmar".
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-pendente", "2026-11-04", 2_000, status: "PENDING"));
        var conta = await ContaAsync(c, Cartao.Id);

        await SincronizarOkAsync(c, item);
        Assert.Empty((await ContaNaTelaAsync(c, item, conta)).GetProperty("faturasDivergentes").EnumerateArray());

        await SincronizarOkAsync(c, item);
        var fatura = (await ContaNaTelaAsync(c, item, conta)).GetProperty("faturasDivergentes").EnumerateArray().Single();
        Assert.Equal("2026-04-10", fatura.GetProperty("vencimento").GetString());
        Assert.Equal(10_000, fatura.GetProperty("diferencaCentavos").GetInt64());
        // A fatura do sistema continua a do calendário (fecha 3, vence 10) e nada é ajustado.
        Assert.Equal(2L, await EscalarAsync<long>(c.Banco,
            $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{conta}' AND fatura_vencimento = '2026-04-10' AND NOT is_deleted"));
        Assert.Equal(4L, await LancamentosAsync(c, conta));
        Assert.Equal("A_CONFIRMAR", await EscalarAsync<string>(c.Banco,
            "SELECT confirmacao FROM lancamentos.transacoes WHERE id_externo = 'tx-pendente'"));
        // Cartão não tem conferência de saldo (decisão 12).
        Assert.Equal(JsonValueKind.Null, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").ValueKind);
    }

    [Fact]
    public async Task Cartao_com_fatura_de_dezembro_paga_em_janeiro_nao_fica_positivo()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Cartao);
        c.Pluggy.CadastrarFatura(Cartao.Id, new FaturaPluggy("fatura-sintetica-dez", new DateOnly(2026, 1, 5), new DateOnly(2025, 12, 28), 80_000));
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-pagamento", "2026-01-05", -80_000, "CREDIT", descricao: "PAGAMENTO EFETUADO"));

        await SincronizarOkAsync(c, item);

        var conta = await ContaAsync(c, Cartao.Id);
        Assert.Equal("-80000|2026-01-01", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || saldo_inicial_em FROM contas.contas WHERE id = '{conta}'"));
        Assert.Equal(-80_000, await SaldoAsync(c, conta, "2026-01-04"));
        Assert.Equal(0, await SaldoAsync(c, conta, "2026-01-06"));
    }

    [Fact]
    public async Task Cartao_sem_fatura_anterior_nasce_com_saldo_inicial_zero_e_sem_conferencia_de_saldo()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Cartao);
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-1", "2026-01-20", 12_345));

        await SincronizarOkAsync(c, item);
        await SincronizarOkAsync(c, item);
        await SincronizarOkAsync(c, item);

        var conta = await ContaAsync(c, Cartao.Id);
        Assert.Equal("0|2026-01-01", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || saldo_inicial_em FROM contas.contas WHERE id = '{conta}'"));
        Assert.Equal(-12_345, await SaldoAsync(c, conta, "2026-11-05"));
        Assert.True(await EscalarAsync<bool>(c.Banco,
            $"SELECT diferenca_centavos IS NULL AND diferencas_seguidas = 0 FROM integracoes.vinculos WHERE id_externo = '{Cartao.Id}'"));
    }

    /// <summary>Corrente e um grupo "Reserva" com dois CDBs (R$ 20.000,00 e R$ 5.000,50), confirmados juntos.</summary>
    private static readonly ContaPluggy CorrenteDoBruno =
        new("conta-sintetica-b", "BANK", "CHECKING_ACCOUNT", "Conta Corrente", null, "0002/99999-9", 80_000, null, null, null);

    /// <summary>
    /// Corrente e um grupo "Reserva" com dois CDBs (R$ 20.000,00 e, por padrão, R$ 5.000,50), confirmados juntos. Com
    /// <paramref name="doBruno"/>, outro item (slot 2, corrente e CDBs do Bruno, grupo "Reserva B").
    /// </summary>
    private static async Task<(Guid Item, string ItemPluggy, Guid Grupo)> NascerComGrupoAsync(Ctx c, long? valorDoSegundo = 500_050, bool doBruno = false,
        InvestimentoPluggy? terceiro = null)
    {
        var (cliente, slot, idSlot, corrente, sufixo) = doBruno ? (c.Bruno, 2, IdSlot2, CorrenteDoBruno, "-b") : (c.Ana, 1, IdSlot1, Corrente, "");
        var itemPluggy = $"item-sintetico-{Guid.NewGuid():N}";
        c.Pluggy.Cadastrar(idSlot, itemPluggy);
        c.Pluggy.CadastrarConta(itemPluggy, corrente);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy($"cdb-sintetico-1{sufixo}", "FIXED_INCOME", "CDB", "CDB 110%", 2_000_000));
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy($"cdb-sintetico-2{sufixo}", "FIXED_INCOME", "CDB", "CDB 120%", valorDoSegundo));
        if (terceiro is not null) c.Pluggy.CadastrarInvestimento(itemPluggy, terceiro);
        var r = await cliente.PostAsJsonAsync("/api/v1/integracoes/conexoes", new { slot, itemId = itemPluggy, codigoBanco = "341" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var item = (await JsonAsync(r)).GetProperty("items")[0].GetProperty("id").GetGuid();
        var nome = doBruno ? "Reserva B" : "Reserva";
        await ConfirmarGrupoAsync(c, item, doBruno, terceiro?.Id);
        var grupo = await EscalarAsync<Guid>(c.Banco, $"SELECT id FROM contas.contas WHERE tipo = 'INVESTIMENTO' AND apelido = '{nome}'");
        return (item, itemPluggy, grupo);
    }

    /// <summary>O pedido de nascimento do grupo (corrente + aplicações); repetir é o que faz uma segunda aba (D18).</summary>
    private static Task ConfirmarGrupoAsync(Ctx c, Guid item, bool doBruno = false, string? terceiro = null)
    {
        var (cliente, corrente, sufixo, nome) = doBruno ? (c.Bruno, CorrenteDoBruno, "-b", "Reserva B") : (c.Ana, Corrente, "", "Reserva");
        var aplicacoes = new List<string> { $"cdb-sintetico-1{sufixo}", $"cdb-sintetico-2{sufixo}" };
        if (terceiro is not null) aplicacoes.Add(terceiro);
        return EsperarAsync(cliente.PostAsJsonAsync($"/api/v1/integracoes/items/{item}/nascimento", new
        {
            contas = new[] { new { idExterno = corrente.Id, acao = "CRIAR", apelido = doBruno ? "Itaú Corrente · Bruno" : "Itaú Corrente · Ana", titularUsuarioId = c.AnaId } },
            aplicacoes = aplicacoes.Select(id => new { idExterno = id, grupo = new { nome } }).ToArray(),
        }), HttpStatusCode.NoContent);
    }

    private static async Task<JsonElement> GrupoNasConexoesAsync(Ctx c, Guid grupo) =>
        (await JsonAsync(await c.Ana.GetAsync("/api/v1/integracoes/conexoes"))).GetProperty("conexoes").EnumerateArray()
            .SelectMany(x => x.GetProperty("items").EnumerateArray()).SelectMany(i => i.GetProperty("contas").EnumerateArray())
            .Single(k => k.GetProperty("contaId").GetGuid() == grupo);

    /// <summary>
    /// D21, item 2: a cada sincronização o grupo guarda o valor no banco (soma dos balance) e a diferença para o saldo do
    /// sistema, sem lançar nada. Conexões e a rota dos grupos mostram os dois.
    /// </summary>
    [Fact]
    public async Task Grupo_guarda_valor_no_banco_e_o_rendimento_entra_na_sincronizacao()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        Assert.Equal("2000000;500050|-", await EstadoDoGrupoAsync(c));
        Assert.Equal(JsonValueKind.Null, (await GrupoNasConexoesAsync(c, grupo)).GetProperty("diferencaCentavos").ValueKind);

        // O CDB rendeu R$ 100,00 no banco: na E6 vira rendimento do sistema, e a conferência lê o saldo depois (D21).
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);

        Assert.Equal("2010000;500050|-", await EstadoDoGrupoAsync(c));
        Assert.Equal($"SISTEMA|RECEITA|10000|rendimento:{grupo}:2026-11-05", await EscalarAsync<string>(c.Banco,
            $"SELECT origem || '|' || natureza || '|' || valor_centavos || '|' || id_externo FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        var naTela = await GrupoNasConexoesAsync(c, grupo);
        Assert.Equal("INVESTIMENTO", naTela.GetProperty("tipo").GetString());
        Assert.Equal(2_510_050, naTela.GetProperty("valorNoBancoCentavos").GetInt64());
        Assert.Equal(JsonValueKind.Null, naTela.GetProperty("diferencaCentavos").ValueKind);
        var grupos = await JsonAsync(await c.Bruno.GetAsync("/api/v1/integracoes/grupos-de-investimento"));
        var doGrupo = grupos.EnumerateArray().Single();
        Assert.Equal(grupo, doGrupo.GetProperty("contaId").GetGuid());
        Assert.Equal(2_510_050, doGrupo.GetProperty("valorNoBancoCentavos").GetInt64());
    }

    /// <summary>D21, item 4: balance sem valor numa aplicação não derruba a sincronização; o grupo fica sem conferência.</summary>
    [Fact]
    public async Task Aplicacao_sem_valor_no_banco_nao_derruba_a_sincronizacao()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", null));

        var r = await SincronizarOkAsync(c, item);

        Assert.Equal(1, r.GetProperty("lancamentosNovos").GetInt32());
        Assert.Equal("2000000;-|-", await EstadoDoGrupoAsync(c));
        var naTela = await GrupoNasConexoesAsync(c, grupo);
        Assert.Equal(JsonValueKind.Null, naTela.GetProperty("valorNoBancoCentavos").ValueKind);
        Assert.Equal(JsonValueKind.Null, naTela.GetProperty("diferencaCentavos").ValueKind);
    }

    /// <summary>Revisão da D21: a aplicação que perde o valor limpa a diferença que o grupo já tinha.</summary>
    [Fact]
    public async Task Aplicacao_que_fica_sem_valor_limpa_a_diferenca_do_grupo()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, _) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        await SincronizarOkAsync(c, item);
        Assert.Equal("2000000;500050|-500050", await EstadoDoGrupoAsync(c));

        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", null));
        await SincronizarOkAsync(c, item);

        Assert.Equal("-;500050|-", await EstadoDoGrupoAsync(c));
    }

    /// <summary>Revisão da D21: grupo arquivado fica sem conferência (decisão 7); o valor da aplicação continua guardado.</summary>
    [Fact]
    public async Task Grupo_arquivado_fica_sem_conferencia()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        await EscalarAsync<int>(c.Banco, $"UPDATE contas.contas SET arquivada = true WHERE id = '{grupo}' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal("2010000;500050|-", await EstadoDoGrupoAsync(c));
    }

    /// <summary>
    /// Revisão da D21: a falha da conferência dos investimentos não muda o resultado das contas nem a última sincronização
    /// do item, e o log não leva nada do banco.
    /// </summary>
    [Fact]
    public async Task Falha_da_conferencia_nao_derruba_a_sincronizacao()
    {
        var logs = new LogsCapturados();
        await using var c = await IniciarAsync(s => s.AddSingleton<ILoggerProvider>(logs));
        var (item, itemPluggy, _) = await NascerComGrupoAsync(c);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        // O banco recusa gravar o valor 9876543210: a conferência falha no SaveChanges. Valor que não aparece por acaso
        // em Guid ou duração de log.
        await EscalarAsync<int>(c.Banco, """
            CREATE FUNCTION integracoes.falhar_no_teste() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'falha sintética'; END $$;
            CREATE TRIGGER falhar_no_teste BEFORE UPDATE ON integracoes.vinculos FOR EACH ROW
            WHEN (NEW.valor_banco_centavos = 9876543210) EXECUTE FUNCTION integracoes.falhar_no_teste();
            SELECT 1
            """);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 9_876_543_210));

        var r = await SincronizarOkAsync(c, item);

        Assert.Equal(1, r.GetProperty("lancamentosNovos").GetInt32());
        Assert.Equal(0, r.GetProperty("contasComFalha").GetInt32());
        Assert.True(await EscalarAsync<bool>(c.Banco, $"SELECT ultima_sincronizacao_em IS NOT NULL FROM integracoes.items WHERE id = '{item}'"));
        Assert.Equal("-;-|-", await EstadoDoGrupoAsync(c));
        Assert.Contains(logs.Linhas, l => l.Contains("conferência dos investimentos", StringComparison.Ordinal));
        foreach (var linha in logs.Linhas)
            foreach (var p in new[] { itemPluggy, "cdb-sintetico-1", "cdb-sintetico-2", "9876543210", "98765432.1", "98.765.432,10" })
                Assert.DoesNotContain(p, linha, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>D21: o casal B não vê o grupo de investimento do casal A (filtro Casal nos vínculos e nas contas).</summary>
    [Fact]
    public async Task Grupos_de_investimento_de_outro_casal_nao_aparecem()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);

        // Outro casal, com um grupo e uma aplicação já conferida, gravados direto no banco.
        var outroCasal = Guid.NewGuid();
        var conexao = Guid.NewGuid();
        var outroItem = Guid.NewGuid();
        var grupoAlheio = Guid.NewGuid();
        await EscalarAsync<int>(c.Banco, $"INSERT INTO identidade.casais (id, nome_familia) VALUES ('{outroCasal}', 'Outra Família') RETURNING 1");
        await EscalarAsync<int>(c.Banco,
            $"INSERT INTO integracoes.conexoes (id, casal_id, usuario_id, slot) VALUES ('{conexao}', '{outroCasal}', '{Guid.NewGuid()}', 1) RETURNING 1");
        await EscalarAsync<int>(c.Banco, "INSERT INTO integracoes.items (id, casal_id, conexao_id, item_id_cifrado, item_id_hmac, banco, estado) " +
                                         $"VALUES ('{outroItem}', '{outroCasal}', '{conexao}', '\\x01', '\\x02', 'Itaú', 'ATIVO') RETURNING 1");
        await EscalarAsync<int>(c.Banco,
            "INSERT INTO contas.contas (id, casal_id, tipo, apelido, saldo_inicial_centavos, saldo_inicial_em, ligada_em) " +
            $"VALUES ('{grupoAlheio}', '{outroCasal}', 'INVESTIMENTO', 'Reserva alheia', 100000, '2026-11-01', now()) RETURNING 1");
        await EscalarAsync<int>(c.Banco,
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id, valor_banco_centavos, situacao_banco, diferenca_centavos) " +
            $"VALUES ('{Guid.NewGuid()}', '{outroCasal}', '{outroItem}', 'INVESTIMENTO', 'cdb-alheio', '{grupoAlheio}', 777700, 'ATIVA', 677700) RETURNING 1");

        foreach (var cliente in new[] { c.Ana, c.Bruno })
        {
            var corpo = await (await cliente.GetAsync("/api/v1/integracoes/grupos-de-investimento")).Content.ReadAsStringAsync();
            var grupos = JsonDocument.Parse(corpo).RootElement.EnumerateArray().Select(g => g.GetProperty("contaId").GetGuid()).ToList();
            Assert.Equal([grupo], grupos);
            Assert.DoesNotContain("777700", corpo, StringComparison.Ordinal);
            var conexoes = await (await cliente.GetAsync("/api/v1/integracoes/conexoes")).Content.ReadAsStringAsync();
            Assert.DoesNotContain(grupoAlheio.ToString(), conexoes, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A rota dos grupos exige sessão, como todo /api/v1.</summary>
    [Fact]
    public async Task Grupos_de_investimento_exigem_sessao()
    {
        await using var c = await IniciarAsync();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await c.Api.CreateClient().GetAsync("/api/v1/integracoes/grupos-de-investimento")).StatusCode);
    }

    /// <summary>
    /// D22: aplicação que vira TOTAL_WITHDRAWAL sai da conferência do grupo (o valor no banco é só o das ACTIVE), e a
    /// resgatada nova não fica aguardando grupo.
    /// </summary>
    [Fact]
    public async Task Resgatada_sai_da_conferencia_quando_muda_de_status()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        Assert.Equal("2000000;500050|-", await EstadoDoGrupoAsync(c));

        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-velho", "FIXED_INCOME", "CDB", "CDB velho", 300_000, "TOTAL_WITHDRAWAL"));
        await SincronizarOkAsync(c, item);

        Assert.Equal("ATIVA;RESGATADA", await EscalarAsync<string>(c.Banco,
            "SELECT string_agg(situacao_banco, ';' ORDER BY id_externo) FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO'"));
        var naTela = await GrupoNasConexoesAsync(c, grupo);
        Assert.Equal(2_000_000, naTela.GetProperty("valorNoBancoCentavos").GetInt64());
        Assert.Equal(-500_050, naTela.GetProperty("diferencaCentavos").GetInt64());
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE id_externo = 'cdb-sintetico-velho'"));
    }

    /// <summary>
    /// D22, correção do que já nasceu: o grupo marcado (a V0019 marca os de antes da regra) tem o saldo inicial refeito só
    /// com as ACTIVE na sincronização seguinte, com auditoria, e a marca sai.
    /// </summary>
    [Fact]
    public async Task Grupo_ja_nascido_refaz_o_saldo_inicial_so_com_as_ativas()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");
        var em = await EscalarAsync<DateTime>(c.Banco, $"SELECT saldo_inicial_em::timestamp FROM contas.contas WHERE id = '{grupo}'");

        await SincronizarOkAsync(c, item);

        Assert.Equal($"2000000|{em:yyyy-MM-dd}|false", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || saldo_inicial_em || '|' || arquivada FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE refazer_saldo_inicial"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco,
            "SELECT count(*) FROM audit.eventos WHERE tabela = 'contas.contas' AND " +
            $"entidade_id = '{grupo}' AND acao = 'UPDATE' AND alteracoes -> 'saldo_inicial_centavos' = '{{\"de\": 2500050, \"para\": 2000000}}'::jsonb"));
        Assert.Equal(JsonValueKind.Null, (await GrupoNasConexoesAsync(c, grupo)).GetProperty("diferencaCentavos").ValueKind);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));

        // Feito uma vez: a mudança seguinte do banco não refaz o saldo inicial (vira diferença).
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000, "ACTIVE"));
        await SincronizarOkAsync(c, item);
        Assert.Equal(2_000_000, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
    }

    /// <summary>D22: grupo já nascido sem nenhuma ACTIVE é arquivado, com saldo inicial 0.</summary>
    [Fact]
    public async Task Grupo_ja_nascido_sem_ativa_e_arquivado_com_saldo_zero()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        foreach (var (id, nome, valor) in new[] { ("cdb-sintetico-1", "CDB 110%", 2_000_000L), ("cdb-sintetico-2", "CDB 120%", 500_050L) })
            c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy(id, "FIXED_INCOME", "CDB", nome, valor, "TOTAL_WITHDRAWAL"));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal("0|true|true", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || arquivada || '|' || (ligada_em IS NOT NULL) FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE refazer_saldo_inicial"));
    }

    /// <summary>D22: sem o status do banco, a correção espera (não arquiva um grupo por falta de informação).</summary>
    [Fact]
    public async Task Grupo_ja_nascido_sem_status_do_banco_espera()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_000_000, null));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, null));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal("2500050|false", await EscalarAsync<string>(c.Banco,
            $"SELECT saldo_inicial_centavos || '|' || arquivada FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(2L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE refazer_saldo_inicial"));
    }

    /// <summary>
    /// Revisão da D22 (Deveria 2): grupo que já tem lançamento (a E6 lança rendimento) não tem o saldo inicial refeito, para
    /// não contar o rendimento duas vezes; a marca sai assim mesmo.
    /// </summary>
    [Fact]
    public async Task Grupo_ja_nascido_com_lancamento_nao_refaz_o_saldo_inicial()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM contas.contas WHERE id = '{grupo}'");
        await EscalarAsync<int>(c.Banco,
            "INSERT INTO lancamentos.transacoes (id, casal_id, conta_id, data, valor_centavos, natureza, descricao_cifrada, origem, id_externo, revisao) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', '{grupo}', '2026-11-04', 1000, 'RECEITA', '\\x01', 'SISTEMA', 'rendimento:sintetico', 'A_REVISAR') RETURNING 1");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE refazer_saldo_inicial"));
    }

    /// <summary>Revisão da D22 (Deveria 3): aplicação do grupo vinda de outro item ainda não lida: a correção espera.</summary>
    [Fact]
    public async Task Grupo_com_aplicacao_de_outro_item_ainda_nao_lida_espera()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM contas.contas WHERE id = '{grupo}'");
        var conexao = Guid.NewGuid();
        var outroItem = Guid.NewGuid();
        await EscalarAsync<int>(c.Banco,
            $"INSERT INTO integracoes.conexoes (id, casal_id, usuario_id, slot) VALUES ('{conexao}', '{casal}', '{Guid.NewGuid()}', 2) RETURNING 1");
        await EscalarAsync<int>(c.Banco, "INSERT INTO integracoes.items (id, casal_id, conexao_id, item_id_cifrado, item_id_hmac, banco, estado) " +
                                         $"VALUES ('{outroItem}', '{casal}', '{conexao}', '\\x01', '\\x02', 'Outro banco', 'ATIVO') RETURNING 1");
        await EscalarAsync<int>(c.Banco, "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id) " +
                                         $"VALUES ('{Guid.NewGuid()}', '{casal}', '{outroItem}', 'INVESTIMENTO', 'cdb-de-outro-banco', '{grupo}') RETURNING 1");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(3L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE refazer_saldo_inicial"));
    }

    // ------------------------------------------------------------------ E6: rendimento na sincronização (D21, D22)

    /// <summary>D21: o primeiro valor de uma aplicação que nasceu sem valor ajusta o saldo inicial e nunca vira rendimento.</summary>
    [Fact]
    public async Task Primeiro_valor_de_aplicacao_sem_valor_ajusta_o_saldo_inicial_e_nao_vira_rendimento()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c, valorDoSegundo: null);
        Assert.Equal(2_000_000, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        await SincronizarOkAsync(c, item);

        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050));
        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(2L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO' AND no_saldo_inicial"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco,
            $"SELECT count(*) FROM audit.eventos WHERE tabela = 'contas.contas' AND entidade_id = '{grupo}' AND acao = 'UPDATE' AND alteracoes ? 'saldo_inicial_centavos'"));
    }

    /// <summary>
    /// Revisão da E6, achado 1: o Contas confirma o saldo inicial na conexão dele; se a sincronização cair depois disso, antes de
    /// gravar a marca, a próxima não soma o valor de novo (o ajuste pendente é refeito com o mesmo alvo, absoluto).
    /// </summary>
    [Fact]
    public async Task Ajuste_da_D21_que_cai_depois_do_Contas_nao_soma_duas_vezes()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c, valorDoSegundo: null);
        await SincronizarOkAsync(c, item);
        await ExecutarAsync(c.Banco,
            "CREATE FUNCTION public.falha_sintetica() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN " +
            "IF NEW.no_saldo_inicial AND NOT OLD.no_saldo_inicial THEN RAISE EXCEPTION 'falha sintetica'; END IF; RETURN NEW; END $$; " +
            "CREATE TRIGGER falha_sintetica BEFORE UPDATE ON integracoes.vinculos FOR EACH ROW EXECUTE FUNCTION public.falha_sintetica();");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050));
        await SincronizarOkAsync(c, item);
        await ExecutarAsync(c.Banco, "DROP TRIGGER falha_sintetica ON integracoes.vinculos; DROP FUNCTION public.falha_sintetica();");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.itens_a_conferir WHERE conta_id = '{grupo}'"));
        Assert.Equal(2L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO' AND no_saldo_inicial"));
    }

    /// <summary>
    /// Revisão da E6, rodada 2, achado 1: enquanto o ajuste de uma aplicação está pendente, a que fica ativa nesse meio tempo
    /// não vira rendimento; entra no saldo inicial no ajuste seguinte, uma vez só.
    /// </summary>
    [Fact]
    public async Task Aplicacao_que_aparece_com_ajuste_pendente_nao_vira_rendimento_nem_entra_duas_vezes()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c, valorDoSegundo: null,
            terceiro: new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 300_000, "PENDING"));
        await SincronizarOkAsync(c, item);
        await ExecutarAsync(c.Banco,
            "CREATE FUNCTION public.falha_sintetica() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN " +
            "IF NEW.saldo_inicial_centavos <> OLD.saldo_inicial_centavos THEN RAISE EXCEPTION 'falha sintetica'; END IF; RETURN NEW; END $$; " +
            "CREATE TRIGGER falha_sintetica BEFORE UPDATE ON contas.contas FOR EACH ROW EXECUTE FUNCTION public.falha_sintetica();");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050));
        await SincronizarOkAsync(c, item);
        await ExecutarAsync(c.Banco, "DROP TRIGGER falha_sintetica ON contas.contas; DROP FUNCTION public.falha_sintetica();");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 300_000));

        await SincronizarOkAsync(c, item);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        await SincronizarOkAsync(c, item);

        Assert.Equal(2_800_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.itens_a_conferir WHERE conta_id = '{grupo}'"));
    }

    /// <summary>
    /// Revisão da E6, rodada 2, achado 2: confirmar de novo um grupo que já nasceu (segunda aba, D18) não remarca as aplicações
    /// (o saldo inicial dele não muda); a que ficou ativa depois entra pelo ajuste da D21, não como rendimento.
    /// </summary>
    [Fact]
    public async Task Confirmar_de_novo_um_grupo_nascido_nao_remarca_as_aplicacoes()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c,
            terceiro: new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000, "PENDING"));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));

        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);

        Assert.Equal(2_600_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>
    /// Revisão da E6, rodada 2, achado 4: grupo da V0019 que não foi refeito (já tinha lançamento) não soma de novo, pela D21, a
    /// aplicação que estava no saldo inicial antigo e voltou a ficar ativa.
    /// </summary>
    [Fact]
    public async Task Grupo_nao_refeito_nao_soma_de_novo_a_aplicacao_que_volta_a_ficar_ativa()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "PENDING"));
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true, " +
                                     "no_saldo_inicial = (id_externo <> 'cdb-sintetico-2') WHERE tipo = 'INVESTIMENTO'");
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050));

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        // Só a diferença negativa da D22 (o grupo não refeito), aberta da sincronização anterior; nada novo.
        Assert.Equal("1|-500050", await EscalarAsync<string>(c.Banco,
            $"SELECT count(*) || '|' || min(valor_centavos) FROM lancamentos.itens_a_conferir WHERE conta_id = '{grupo}' AND tipo = 'DIFERENCA_NEGATIVA'"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>
    /// Revisão da E6, rodada 3, achado 4 (limite de cima): aplicação nova no mesmo dia em que as antigas renderam entra pelo
    /// valor dela; o que as antigas renderam continua sendo rendimento.
    /// </summary>
    [Fact]
    public async Task Aplicacao_nova_no_dia_de_rendimento_entra_pelo_valor_dela_e_o_resto_e_rendimento()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c,
            terceiro: new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000, "PENDING"));
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_600_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal("RECEITA|10000", await EscalarAsync<string>(c.Banco,
            $"SELECT string_agg(natureza || '|' || valor_centavos, ';') FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>
    /// Revisão da E6, rodada 3, achados 2 e 4 (limite de baixo): com uma diferença negativa já aberta no grupo, a aplicação nova
    /// entra pelo valor dela e a diferença aberta continua com o valor de antes (não é comida pelo ajuste).
    /// </summary>
    [Fact]
    public async Task Aplicacao_nova_com_diferenca_negativa_aberta_entra_inteira()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c,
            terceiro: new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000, "PENDING"));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 1_990_000));
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_600_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal("ABERTO|-10000", await EscalarAsync<string>(c.Banco,
            $"SELECT string_agg(estado || '|' || valor_centavos, ';') FROM lancamentos.itens_a_conferir WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>
    /// Revisão da E6, rodada 3, achado 1: o grupo com aplicação de outro item espera também o aporte ou resgate desse outro item
    /// em "A conferir" (nem ajuste da D21 nem rendimento), mesmo quando quem sincroniza é este item.
    /// </summary>
    [Fact]
    public async Task Grupo_com_aplicacao_de_outro_item_espera_o_aporte_desse_item()
    {
        await using var c = await IniciarAsync();
        var (item, _, grupo) = await NascerComGrupoAsync(c);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM contas.contas WHERE id = '{grupo}'");
        Guid conexao = Guid.NewGuid(), outroItem = Guid.NewGuid(), correnteDoOutro = Guid.NewGuid();
        await ExecutarAsync(c.Banco,
            $"INSERT INTO integracoes.conexoes (id, casal_id, usuario_id, slot) VALUES ('{conexao}', '{casal}', '{Guid.NewGuid()}', 2); " +
            "INSERT INTO integracoes.items (id, casal_id, conexao_id, item_id_cifrado, item_id_hmac, banco, estado) " +
            $"VALUES ('{outroItem}', '{casal}', '{conexao}', '\\x01', '\\x02', 'Outro banco', 'ATIVO'); " +
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', '{outroItem}', 'CONTA', 'corrente-de-outro-banco', '{correnteDoOutro}'); " +
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id, situacao_banco, valor_banco_centavos) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', '{outroItem}', 'INVESTIMENTO', 'cdb-de-outro-banco', '{grupo}', 'ATIVA', 100000); " +
            "INSERT INTO lancamentos.itens_a_conferir (id, casal_id, tipo, chave, conta_id, valor_centavos, data) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', 'APORTE_OU_RESGATE', 'movimento:sintetico', '{correnteDoOutro}', -100000, '2026-11-05');");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>Decisão 3: aplicação ou resgate aberto em "A conferir" segura só o rendimento dos grupos do mesmo item.</summary>
    [Fact]
    public async Task Aporte_pendente_segura_so_os_grupos_do_mesmo_item()
    {
        await using var c = await IniciarAsync();
        var (itemA, pluggyA, grupoA) = await NascerComGrupoAsync(c);
        var (itemB, pluggyB, grupoB) = await NascerComGrupoAsync(c, doBruno: true);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-03", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        c.Pluggy.AtualizarInvestimento(pluggyA, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        c.Pluggy.AtualizarInvestimento(pluggyB, new InvestimentoPluggy("cdb-sintetico-1-b", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));

        await SincronizarOkAsync(c, itemA);
        await SincronizarOkAsync(c, itemB, c.Bruno);

        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupoA}'"));
        Assert.Equal(10_000, await EscalarAsync<long>(c.Banco, $"SELECT valor_centavos FROM lancamentos.transacoes WHERE conta_id = '{grupoB}'"));
        Assert.Equal("APORTE_OU_RESGATE|ABERTO", await EscalarAsync<string>(c.Banco, "SELECT tipo || '|' || estado FROM lancamentos.itens_a_conferir"));
    }

    /// <summary>D22: a diferença negativa de um grupo que não foi refeito (já tinha lançamento) vai para "A conferir", não é rendimento.</summary>
    [Fact]
    public async Task Diferenca_negativa_de_grupo_nao_refeito_nao_e_rendimento()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-2", "FIXED_INCOME", "CDB", "CDB 120%", 500_050, "TOTAL_WITHDRAWAL"));
        await EscalarAsync<int>(c.Banco, "UPDATE integracoes.vinculos SET refazer_saldo_inicial = true WHERE tipo = 'INVESTIMENTO' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal("DIFERENCA_NEGATIVA|ABERTO|-500050", await EscalarAsync<string>(c.Banco,
            "SELECT tipo || '|' || estado || '|' || valor_centavos FROM lancamentos.itens_a_conferir"));
    }

    /// <summary>E6, 6.2: a sincronização reconhece a transferência entre a corrente e a poupança do casal.</summary>
    [Fact]
    public async Task Sincronizacao_reconhece_transferencia_entre_contas_do_casal()
    {
        await using var c = await IniciarAsync();
        var poupanca = new ContaPluggy("poupanca-sintetica-1", "BANK", "SAVINGS_ACCOUNT", "Poupança", null, "0001/12345-7", 10_000, null, null, null);
        var (item, _) = await NascerAsync(c, Corrente, poupanca);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-saida", "2026-11-03", -10_000, descricao: "TED MESMA TITULARIDADE", categoria: "04000000"));
        c.Pluggy.CadastrarTransacao(poupanca.Id, Tx("tx-entrada", "2026-11-03", 10_000, tipo: "CREDIT", descricao: "TED MESMA TITULARIDADE", categoria: "04000000"));

        await SincronizarOkAsync(c, item);

        Assert.Equal("TRANSFERENCIA;TRANSFERENCIA", await EscalarAsync<string>(c.Banco,
            "SELECT string_agg(natureza, ';') FROM lancamentos.transacoes WHERE id_externo IN ('tx-saida', 'tx-entrada')"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco,
            "SELECT count(DISTINCT grupo_id) FROM lancamentos.transacoes WHERE id_externo IN ('tx-saida', 'tx-entrada')"));
    }

    /// <summary>"valor de cada aplicação (ordem do id externo)|diferença do grupo".</summary>
    private static Task<string> EstadoDoGrupoAsync(Ctx c) => EscalarAsync<string>(c.Banco,
        "SELECT string_agg(coalesce(valor_banco_centavos::text, '-'), ';' ORDER BY id_externo) || '|' || " +
        "coalesce(max(diferenca_centavos)::text, '-') FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO'");

    [Fact]
    public async Task Aplicacao_nova_espera_o_grupo()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy) = await NascerAsync(c, Corrente);
        var contas = await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM contas.contas");
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-novo", "FIXED_INCOME", "CDB", "CDB Sintético", 1_000_000));

        await SincronizarOkAsync(c, item);
        await SincronizarOkAsync(c, item);

        Assert.Equal(1L, await EscalarAsync<long>(c.Banco,
            "SELECT count(*) FROM integracoes.vinculos WHERE id_externo = 'cdb-sintetico-novo' AND tipo = 'INVESTIMENTO' AND conta_id IS NULL AND NOT is_deleted"));
        Assert.Equal(contas, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM contas.contas"));
        var descoberta = await JsonAsync(await c.Ana.GetAsync($"/api/v1/integracoes/items/{item}/descoberta"));
        Assert.Equal("cdb-sintetico-novo", descoberta.GetProperty("aplicacoes").EnumerateArray().Single().GetProperty("idExterno").GetString());
    }

    /// <summary>
    /// D18 (E3, nota H) e D19 (item 3c): duas abas confirmando juntas podem deixar uma conta ligada que nenhum vínculo aponta.
    /// A sincronização a reconcilia: sem lançamentos, é arquivada; com lançamentos digitados, volta a ser manual (o casal
    /// decide o que fazer com eles). A conta ligada de verdade e a ligada já arquivada ficam como estão.
    /// </summary>
    [Fact]
    public async Task Conta_ligada_orfa_e_reconciliada()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM integracoes.items WHERE id = '{item}'");
        var vazia = Guid.CreateVersion7();
        var arquivada = Guid.CreateVersion7();
        foreach (var (id, apelido, arq) in new[] { (vazia, "Itaú Corrente · Ana (2)", false), (arquivada, "Antiga do banco", true) })
            await EscalarAsync<int>(c.Banco,
                "INSERT INTO contas.contas (id, casal_id, tipo, apelido, saldo_inicial_centavos, saldo_inicial_em, arquivada, ligada_em) " +
                $"VALUES ('{id}', '{casal}', 'CORRENTE', '{apelido}', 0, '2026-01-01', {arq}, now()) RETURNING 1");
        // Com lançamento digitado: manual com um lançamento, depois ligada (LIGAR pela metade) sem vínculo.
        var r = await c.Ana.PostAsJsonAsync("/api/v1/contas", new
        {
            tipo = "CORRENTE", apelido = "Carteira da Ana", saldoInicialCentavos = 0L, saldoInicialEm = "2026-01-01",
        });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var comLancamento = Guid.Parse(r.Headers.Location!.ToString().Split('/').Last());
        var categorias = await JsonAsync(await c.Ana.GetAsync("/api/v1/categorias"));
        var mercado = categorias.EnumerateArray().First(x => x.GetProperty("nome").GetString() == "Mercado").GetProperty("id").GetGuid();
        await EsperarAsync(c.Ana.PostAsJsonAsync("/api/v1/lancamentos", new
        {
            chaveIdempotente = Guid.NewGuid(), contaId = comLancamento, natureza = "DESPESA", valorCentavos = 2_500L, data = "2026-11-04",
            descricao = "Padaria", categoriaId = mercado,
        }), HttpStatusCode.Created);
        await EscalarAsync<int>(c.Banco, $"UPDATE contas.contas SET ligada_em = now() WHERE id = '{comLancamento}' RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal("false|true|false", await EstadoDaContaAsync(c, vazia));
        Assert.Equal("false|false|false", await EstadoDaContaAsync(c, comLancamento));
        Assert.Equal("true|true|false", await EstadoDaContaAsync(c, arquivada));
        Assert.Equal("true|false|false", await EstadoDaContaAsync(c, await ContaAsync(c, Corrente.Id)));
        // Volta a ser manual: recebe lançamento à mão de novo.
        await EsperarAsync(c.Ana.PostAsJsonAsync("/api/v1/lancamentos", new
        {
            chaveIdempotente = Guid.NewGuid(), contaId = comLancamento, natureza = "DESPESA", valorCentavos = 1_000L, data = "2026-11-04",
            descricao = "Feira", categoriaId = mercado,
        }), HttpStatusCode.Created);
    }

    /// <summary>"ligada|arquivada|apagada" da conta.</summary>
    private static Task<string> EstadoDaContaAsync(Ctx c, Guid conta) => EscalarAsync<string>(c.Banco,
        $"SELECT (ligada_em IS NOT NULL) || '|' || arquivada || '|' || is_deleted FROM contas.contas WHERE id = '{conta}'");

    [Fact]
    public async Task Conta_nao_importada_nao_sincroniza()
    {
        await using var c = await IniciarAsync();
        var itemPluggy = $"item-sintetico-{Guid.NewGuid():N}";
        c.Pluggy.Cadastrar(IdSlot1, itemPluggy);
        c.Pluggy.CadastrarConta(itemPluggy, Cartao);
        var r = await c.Ana.PostAsJsonAsync("/api/v1/integracoes/conexoes", new { slot = 1, itemId = itemPluggy, codigoBanco = "341" });
        var item = (await JsonAsync(r)).GetProperty("items")[0].GetProperty("id").GetGuid();
        await EsperarAsync(c.Ana.PostAsJsonAsync($"/api/v1/integracoes/items/{item}/nascimento",
            new { contas = new[] { new { idExterno = Cartao.Id, acao = "NAO_IMPORTAR" } }, aplicacoes = Array.Empty<object>() }), HttpStatusCode.NoContent);
        c.Pluggy.CadastrarTransacao(Cartao.Id, Tx("tx-1", "2026-11-03", 5_000));

        var resumo = await SincronizarOkAsync(c, item);

        Assert.Equal(0, resumo.GetProperty("contasSincronizadas").GetInt32());
        Assert.Empty(c.Pluggy.LeiturasDeTransacoes);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.transacoes"));
    }

    [Fact]
    public async Task Sincronizacao_nao_vaza_id_valor_nem_descricao_do_banco()
    {
        var logs = new LogsCapturados();
        await using var c = await IniciarAsync(s => s.AddSingleton<ILoggerProvider>(logs));
        var (item, itemPluggy) = await NascerAsync(c, Corrente, Cartao);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-sintetica-vazamento", "2026-11-03", -31_337, descricao: "FARMACIA ZULEICA SINTETICA"));
        c.Pluggy.CadastrarFatura(Cartao.Id, new FaturaPluggy("fatura-sintetica-vazamento", new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 3), 50_000));
        c.Pluggy.ContasComFalha[Cartao.Id] = true;
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-vazamento", "FIXED_INCOME", "CDB", "CDB", 1_000));

        var r = await SincronizarAsync(c.Ana, item);
        var corpo = await r.Content.ReadAsStringAsync();
        var tela = await (await c.Ana.GetAsync("/api/v1/integracoes/conexoes")).Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains(logs.Linhas, l => l.Contains("falhou", StringComparison.Ordinal));
        string[] proibidos = [Corrente.Id, Cartao.Id, itemPluggy, "tx-sintetica-vazamento", "fatura-sintetica-vazamento", "cdb-sintetico-vazamento",
            "ZULEICA", "31337", "313,37", "-31337"];
        foreach (var texto in logs.Linhas.Append(corpo).Append(tela))
            foreach (var p in proibidos)
                Assert.DoesNotContain(p, texto, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Outro_conjuge_recebe_403()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);

        var r = await SincronizarAsync(c.Bruno, item);

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Empty(c.Pluggy.LeiturasDeTransacoes);
    }

    [Fact]
    public async Task Pluggy_fora_do_ar_da_503_e_registra_so_a_tentativa()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.Falha = new HttpRequestException("rede sintética fora");

        var r = await SincronizarAsync(c.Ana, item);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.True(await EscalarAsync<bool>(c.Banco,
            $"SELECT ultima_sincronizacao_em IS NULL AND ultima_tentativa_em IS NOT NULL FROM integracoes.items WHERE id = '{item}'"));
    }
    /// <summary>
    /// Revisão da E4 (achado 1): conta manual da Fase 1 ligada ao banco (LIGAR) com o histórico digitado. O banco traz o mesmo
    /// histórico; a diferença com o banco aponta a duplicidade e o casal apaga os manuais (são dele). Depois disso, fecha.
    /// </summary>
    [Fact]
    public async Task Ligar_conta_com_historico_manual_deixa_o_casal_limpar_o_que_veio_em_dobro()
    {
        await using var c = await IniciarAsync();
        var r = await c.Ana.PostAsJsonAsync("/api/v1/contas", new
        {
            tipo = "CORRENTE", apelido = "Itaú da Fase 1", saldoInicialCentavos = 180_000L, saldoInicialEm = "2026-01-01",
        });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var conta = Guid.Parse(r.Headers.Location!.ToString().Split('/').Last());
        var categorias = await JsonAsync(await c.Ana.GetAsync("/api/v1/categorias"));
        var mercado = categorias.EnumerateArray().Single(k => k.GetProperty("nome").GetString() == "Mercado").GetProperty("id").GetGuid();
        var manual = await c.Ana.PostAsJsonAsync("/api/v1/lancamentos", new
        {
            chaveIdempotente = Guid.NewGuid(), contaId = conta, natureza = "DESPESA", valorCentavos = 30_000L, data = "2026-11-03",
            descricao = "Mercado", categoriaId = mercado,
        });
        Assert.Equal(HttpStatusCode.Created, manual.StatusCode);
        var idManual = (await JsonAsync(manual)).GetProperty("id").GetGuid();

        var itemPluggy = $"item-sintetico-{Guid.NewGuid():N}";
        c.Pluggy.Cadastrar(IdSlot1, itemPluggy);
        c.Pluggy.CadastrarConta(itemPluggy, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-janeiro", "2026-01-05", -1_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        var rc = await c.Ana.PostAsJsonAsync("/api/v1/integracoes/conexoes", new { slot = 1, itemId = itemPluggy, codigoBanco = "341" });
        var item = (await JsonAsync(rc)).GetProperty("items")[0].GetProperty("id").GetGuid();
        await EsperarAsync(c.Ana.PostAsJsonAsync($"/api/v1/integracoes/items/{item}/nascimento", new
        {
            contas = new[] { new { idExterno = Corrente.Id, acao = "LIGAR", contaExistenteId = conta } }, aplicacoes = Array.Empty<object>(),
        }), HttpStatusCode.NoContent);

        await SincronizarOkAsync(c, item);
        await SincronizarOkAsync(c, item);
        // Em dobro: o banco tem 1.500,00 e o sistema, 1.500,00 − 300,00 do manual.
        Assert.Equal(30_000, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").GetInt64());

        await EsperarAsync(c.Ana.DeleteAsync($"/api/v1/lancamentos/{idManual}"), HttpStatusCode.NoContent);
        await SincronizarOkAsync(c, item);

        Assert.Equal(150_000, await SaldoAsync(c, conta, "2026-11-05"));
        Assert.Equal(JsonValueKind.Null, (await ContaNaTelaAsync(c, item, conta)).GetProperty("diferencaCentavos").ValueKind);
    }

    [Fact]
    public async Task Reconciliacao_nao_desliga_conta_do_conjuge_de_outro_casal_nem_do_nascimento_pela_metade()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM integracoes.items WHERE id = '{item}'");

        // Conta do Bruno, por um item da conexão dele.
        var pluggyDoBruno = $"item-sintetico-{Guid.NewGuid():N}";
        var contaDoBruno = Corrente with { Id = "conta-sintetica-do-bruno", AgenciaEConta = "0002/54321-0" };
        c.Pluggy.Cadastrar(IdSlot2, pluggyDoBruno);
        c.Pluggy.CadastrarConta(pluggyDoBruno, contaDoBruno);
        var rb = await c.Bruno.PostAsJsonAsync("/api/v1/integracoes/conexoes", new { slot = 2, itemId = pluggyDoBruno, codigoBanco = "341" });
        Assert.Equal(HttpStatusCode.Created, rb.StatusCode);
        var itemDoBruno = (await JsonAsync(rb)).GetProperty("items")[0].GetProperty("id").GetGuid();
        var bruno = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM identidade.usuarios WHERE nome_completo = 'Bruno Teste'");
        await EsperarAsync(c.Bruno.PostAsJsonAsync($"/api/v1/integracoes/items/{itemDoBruno}/nascimento", new
        {
            contas = new[] { new { idExterno = contaDoBruno.Id, acao = "CRIAR", apelido = "Itaú Corrente · Bruno", titularUsuarioId = bruno } },
            aplicacoes = Array.Empty<object>(),
        }), HttpStatusCode.NoContent);

        // Conta ligada de outro casal, sem vínculo nenhum.
        var outroCasal = Guid.NewGuid();
        var contaAlheia = Guid.NewGuid();
        await EscalarAsync<int>(c.Banco, $"INSERT INTO identidade.casais (id, nome_familia) VALUES ('{outroCasal}', 'Outra Família') RETURNING 1");
        await EscalarAsync<int>(c.Banco,
            "INSERT INTO contas.contas (id, casal_id, tipo, apelido, saldo_inicial_centavos, saldo_inicial_em, ligada_em) " +
            $"VALUES ('{contaAlheia}', '{outroCasal}', 'CORRENTE', 'Alheia', 0, '2026-01-01', now()) RETURNING 1");

        // Nascimento pela metade: o vínculo já aponta para um id que ainda não é conta.
        var aindaNaoNasceu = Guid.CreateVersion7();
        c.Pluggy.CadastrarConta(pluggyDoBruno, Cartao);
        await EscalarAsync<int>(c.Banco,
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id) " +
            $"VALUES ('{Guid.CreateVersion7()}', '{casal}', '{itemDoBruno}', 'CARTAO', '{Cartao.Id}', '{aindaNaoNasceu}') RETURNING 1");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM contas.contas WHERE casal_id = '{casal}' AND ligada_em IS NOT NULL"));
        Assert.True(await EscalarAsync<bool>(c.Banco, $"SELECT ligada_em IS NOT NULL FROM contas.contas WHERE id = '{contaAlheia}'"));
        Assert.Equal(aindaNaoNasceu, await EscalarAsync<Guid>(c.Banco, $"SELECT conta_id FROM integracoes.vinculos WHERE id_externo = '{Cartao.Id}'"));
    }

    [Fact]
    public async Task Sincronizacoes_simultaneas_do_mesmo_item_nao_duplicam_nem_perdem_a_conferencia()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-janeiro", "2026-01-05", -1_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));

        // Leitura lenta: sem a trava, as duas se sobreporiam na Pluggy (revisão da E4, rodada 2, nota 5).
        c.Pluggy.AtrasoNasTransacoes = TimeSpan.FromMilliseconds(300);
        var primeiras = await Task.WhenAll(SincronizarAsync(c.Ana, item), SincronizarAsync(c.Ana, item));
        Assert.All(primeiras, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var conta = await ContaAsync(c, Corrente.Id);
        Assert.Equal(2L, await LancamentosAsync(c, conta));
        Assert.Equal(150_000, await SaldoAsync(c, conta, "2026-11-05"));

        c.Pluggy.AtualizarConta(itemPluggy, Corrente with { SaldoCentavos = 151_000 });
        var seguintes = await Task.WhenAll(SincronizarAsync(c.Ana, item), SincronizarAsync(c.Ana, item));
        Assert.All(seguintes, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(2, await EscalarAsync<short>(c.Banco, $"SELECT diferencas_seguidas FROM integracoes.vinculos WHERE id_externo = '{Corrente.Id}'"));
        Assert.Equal(4, c.Pluggy.LeiturasDeTransacoes.Count);
        Assert.Equal(1, c.Pluggy.MaximoDeLeiturasJuntas);
    }

    /// <summary>Revisão da E4 (achado 4): com o item ainda atualizando no banco, o que sumiu do lote não é apagado.</summary>
    [Fact]
    public async Task Item_que_nao_esta_atualizado_no_banco_nao_apaga_o_que_sumiu()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-janeiro", "2026-01-05", -1_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-padaria", "2026-11-04", -2_000));
        await SincronizarOkAsync(c, item);
        var conta = await ContaAsync(c, Corrente.Id);

        c.Pluggy.Cadastrar(IdSlot1, itemPluggy, status: "UPDATING");
        c.Pluggy.RemoverTransacao(Corrente.Id, "tx-padaria");
        await SincronizarOkAsync(c, item);
        Assert.Equal(3L, await LancamentosAsync(c, conta));

        // D19: com o item atualizado, só a segunda sincronização seguida sem a linha apaga.
        c.Pluggy.Cadastrar(IdSlot1, itemPluggy);
        await SincronizarOkAsync(c, item);
        Assert.Equal(3L, await LancamentosAsync(c, conta));
        await SincronizarOkAsync(c, item);
        Assert.Equal(2L, await LancamentosAsync(c, conta));

        // Apagada por ausência: se o banco manda de novo, ela volta (a mesma linha, sem duplicar).
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-padaria", "2026-11-04", -2_000));
        await SincronizarOkAsync(c, item);
        Assert.Equal(3L, await LancamentosAsync(c, conta));
        Assert.Equal(3L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{conta}'"));
    }

    /// <summary>Revisão da E4 (achado 4): lote vazio com a janela cheia é resposta suspeita; nada é apagado.</summary>
    [Fact]
    public async Task Lote_vazio_com_a_janela_cheia_nao_apaga()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-janeiro", "2026-01-05", -1_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-mercado", "2026-11-03", -30_000));
        await SincronizarOkAsync(c, item);
        var conta = await ContaAsync(c, Corrente.Id);

        c.Pluggy.RemoverTransacao(Corrente.Id, "tx-mercado");
        c.Pluggy.RemoverTransacao(Corrente.Id, "tx-janeiro");
        await SincronizarOkAsync(c, item);

        Assert.Equal(2L, await LancamentosAsync(c, conta));
    }

    /// <summary>Revisão do E6a, D3: a falha do reconhecimento só vai para o log; o que as contas importaram fica.</summary>
    [Fact]
    public async Task Falha_do_reconhecimento_nao_desfaz_a_importacao()
    {
        await using var c = await IniciarAsync();
        var (item, _) = await NascerAsync(c, Corrente);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-pix", "2026-11-03", -10_000, descricao: "PIX MESMA TITULARIDADE", categoria: "04000000"));
        await ExecutarAsync(c.Banco,
            "CREATE FUNCTION public.falha_sintetica() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'falha sintetica'; END $$; " +
            "CREATE TRIGGER falha_sintetica BEFORE INSERT ON lancamentos.itens_a_conferir FOR EACH ROW EXECUTE FUNCTION public.falha_sintetica();");

        await SincronizarOkAsync(c, item);

        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.transacoes WHERE id_externo = 'tx-pix'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir"));
    }

    // ------------------------------------------------------------------ D24 (CEO): regras da 6.3

    /// <summary>D24, Q1: aplicação que entra no grupo depois do nascimento é aporte: vai para "A conferir", não para o saldo inicial.</summary>
    [Fact]
    public async Task Aplicacao_que_entra_depois_do_nascimento_vai_para_a_conferir_como_aporte()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");

        await SincronizarOkAsync(c, item);

        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal("APLICACAO_NOVA|ABERTO|100000", await EscalarAsync<string>(c.Banco,
            $"SELECT tipo || '|' || estado || '|' || valor_centavos FROM lancamentos.itens_a_conferir WHERE conta_id = '{grupo}'"));
    }

    /// <summary>D24, Q1: o aporte da corrente resolvido no grupo fecha a aplicação nova; a sincronização seguinte não vê diferença.</summary>
    [Fact]
    public async Task Aporte_resolvido_fecha_a_aplicacao_nova()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(1);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-06", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var aporte = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{aporte}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal("APLICACAO_NOVA|RESOLVIDO|PAREADO_AUTOMATICAMENTE", await EscalarAsync<string>(c.Banco,
            "SELECT tipo || '|' || estado || '|' || resolucao FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'"));
        Assert.Equal("1|100000", await EscalarAsync<string>(c.Banco,
            $"SELECT count(*) || '|' || sum(valor_centavos) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE estado = 'ABERTO'"));
    }

    /// <summary>D24, Q1: a aplicação nova resolvida como aporte da corrente pareia com o débito que veio do banco.</summary>
    [Fact]
    public async Task Aplicacao_nova_resolvida_como_aporte_da_corrente()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(1);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-06", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var nova = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'");
        var corrente = await ContaAsync(c, Corrente.Id);

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = corrente })).StatusCode);

        Assert.Equal("TRANSFERENCIA", await EscalarAsync<string>(c.Banco, "SELECT natureza FROM lancamentos.transacoes WHERE id_externo = 'tx-aplicacao'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE estado = 'ABERTO'"));
        Assert.Equal("1|100000", await EscalarAsync<string>(c.Banco,
            $"SELECT count(*) || '|' || sum(valor_centavos) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        await SincronizarOkAsync(c, item);
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE estado = 'ABERTO'"));
    }

    /// <summary>D24, Q3/Q4: grupo sem ponto de partida leva a diferença acumulada uma vez para "A conferir", e ela não vira rendimento.</summary>
    [Fact]
    public async Task Grupo_sem_ponto_de_partida_leva_a_diferenca_acumulada_uma_vez_para_a_conferir()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_015_000));

        await SincronizarOkAsync(c, item);

        Assert.Equal($"DIFERENCA_ACUMULADA|ABERTO|10000|{2_510_050}", await EscalarAsync<string>(c.Banco,
            "SELECT tipo || '|' || estado || '|' || valor_centavos || '|' || saldo_inicial_alvo_centavos FROM lancamentos.itens_a_conferir"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO' AND partida_em IS NULL"));
        var opcoes = (await JsonAsync(await c.Ana.GetAsync("/api/v1/a-conferir"))).EnumerateArray().Single().GetProperty("opcoes")
            .EnumerateArray().Select(o => o.GetString()).ToList();
        Assert.Equal(["RENDIMENTO", "AJUSTAR_SALDO_INICIAL", "DEIXAR_PARA_DEPOIS"], opcoes);
    }

    /// <summary>D24, Q3/Q4: "é rendimento" lança a diferença acumulada como rendimento; depois, o que render é rendimento do dia.</summary>
    [Fact]
    public async Task Diferenca_acumulada_como_rendimento()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        var acumulada = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "RENDIMENTO" })).StatusCode);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_015_000));
        await SincronizarOkAsync(c, item);

        Assert.Equal("RECEITA|10000;RECEITA|5000", await EscalarAsync<string>(c.Banco,
            $"SELECT string_agg(natureza || '|' || valor_centavos, ';' ORDER BY valor_centavos DESC) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
    }

    /// <summary>D24, Q3/Q4: "ajustar o saldo inicial" leva a diferença acumulada ao saldo inicial (auditado), sem lançamento.</summary>
    [Fact]
    public async Task Diferenca_acumulada_ajusta_o_saldo_inicial()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        var acumulada = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "AJUSTAR_SALDO_INICIAL" })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal(2_510_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal("RESOLVIDO|AJUSTAR_SALDO_INICIAL", await EscalarAsync<string>(c.Banco,
            "SELECT estado || '|' || resolucao FROM lancamentos.itens_a_conferir"));
    }

    /// <summary>D24, Q3/Q4: diferença acumulada negativa oferece ajustar o saldo inicial ou IR/IOF e taxa, nunca rendimento.</summary>
    [Fact]
    public async Task Diferenca_acumulada_negativa_nao_oferece_rendimento()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, _) = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 1_990_000));

        await SincronizarOkAsync(c, item);

        var opcoes = (await JsonAsync(await c.Ana.GetAsync("/api/v1/a-conferir"))).EnumerateArray().Single().GetProperty("opcoes")
            .EnumerateArray().Select(o => o.GetString()).ToList();
        Assert.Equal(["AJUSTAR_SALDO_INICIAL", "IR_IOF_TAXA", "DEIXAR_PARA_DEPOIS"], opcoes);
    }

    /// <summary>D24, Q5: o rendimento retido pelo aporte em "A conferir" entra na sincronização seguinte ao aporte resolvido.</summary>
    [Fact]
    public async Task Rendimento_retido_entra_depois_do_aporte_resolvido()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(1);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-06", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_110_000));
        await SincronizarOkAsync(c, item);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        var aporte = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{aporte}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal("RECEITA|10000", await EscalarAsync<string>(c.Banco,
            $"SELECT natureza || '|' || valor_centavos FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'RECEITA'"));
    }

    /// <summary>Revisão da E6, rodada 4, D2: o grupo com aplicação de outro item não rende enquanto o aporte desse item está aberto.</summary>
    [Fact]
    public async Task Grupo_com_aplicacao_de_outro_item_nao_rende_com_o_aporte_dele_aberto()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        var casal = await EscalarAsync<Guid>(c.Banco, $"SELECT casal_id FROM contas.contas WHERE id = '{grupo}'");
        Guid conexao = Guid.NewGuid(), outroItem = Guid.NewGuid(), correnteDoOutro = Guid.NewGuid();
        await ExecutarAsync(c.Banco,
            $"INSERT INTO integracoes.conexoes (id, casal_id, usuario_id, slot) VALUES ('{conexao}', '{casal}', '{Guid.NewGuid()}', 2); " +
            "INSERT INTO integracoes.items (id, casal_id, conexao_id, item_id_cifrado, item_id_hmac, banco, estado) " +
            $"VALUES ('{outroItem}', '{casal}', '{conexao}', '\\x01', '\\x02', 'Outro banco', 'ATIVO'); " +
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', '{outroItem}', 'CONTA', 'corrente-de-outro-banco', '{correnteDoOutro}'); " +
            "INSERT INTO lancamentos.itens_a_conferir (id, casal_id, tipo, chave, conta_id, valor_centavos, data) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', 'APORTE_OU_RESGATE', 'movimento:sintetico', '{correnteDoOutro}', -100000, '2026-11-05'); " +
            "INSERT INTO integracoes.vinculos (id, casal_id, item_id, tipo, id_externo, conta_id, situacao_banco, valor_banco_centavos, no_saldo_inicial, partida_em) " +
            $"VALUES ('{Guid.NewGuid()}', '{casal}', '{outroItem}', 'INVESTIMENTO', 'cdb-de-outro-banco', '{grupo}', 'ATIVA', 0, true, '2026-11-05');");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));

        await SincronizarOkAsync(c, item);

        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    // ------------------------------------------------------------------ Revisão do E6b, rodada 1

    /// <summary>Grupo sem ponto de partida e com aplicação nova, para a rodada 1 do E6b.</summary>
    private static async Task<(Guid Item, string ItemPluggy, Guid Grupo)> GrupoSemPartidaAsync(Ctx c)
    {
        var r = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        return r;
    }

    /// <summary>B2: o ponto de partida espera o aporte em "A conferir" (a diferença acumulada não leva o dinheiro do aporte).</summary>
    [Fact]
    public async Task Ponto_de_partida_espera_o_aporte_aberto()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, _) = await GrupoSemPartidaAsync(c);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-05", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_100_000));

        await SincronizarOkAsync(c, item);

        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE tipo = 'DIFERENCA_ACUMULADA'"));
        Assert.Equal(2L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM integracoes.vinculos WHERE tipo = 'INVESTIMENTO' AND partida_em IS NULL"));
    }

    /// <summary>B3: aplicação nova num grupo de antes da E6 não dá o ponto de partida ao grupo; a diferença acumulada abre.</summary>
    [Fact]
    public async Task Aplicacao_nova_em_grupo_sem_partida_nao_tira_a_diferenca_acumulada()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await GrupoSemPartidaAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");

        await SincronizarOkAsync(c, item);

        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE tipo = 'DIFERENCA_ACUMULADA'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
    }

    /// <summary>B4: o aporte resolvido antes de a aplicação nova aparecer fecha a aplicação nova pelo "É aporte" da corrente, sem dobrar.</summary>
    [Fact]
    public async Task Aplicacao_nova_depois_do_aporte_resolvido_reconhece_o_aporte()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(1);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-06", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        await SincronizarOkAsync(c, item);
        var aporte = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{aporte}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var nova = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'");

        var r = await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = await ContaAsync(c, Corrente.Id) });

        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal("1|100000", await EscalarAsync<string>(c.Banco,
            $"SELECT count(*) || '|' || sum(valor_centavos) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        await SincronizarOkAsync(c, item);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE estado = 'ABERTO'"));
    }

    /// <summary>B5: aporte de conta manual na aplicação nova cria as duas pernas; sem débito na corrente, 409.</summary>
    [Fact]
    public async Task Aplicacao_nova_de_conta_manual_e_sem_debito()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var nova = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'");
        var semDebito = await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = await ContaAsync(c, Corrente.Id) });
        Assert.Equal(HttpStatusCode.Conflict, semDebito.StatusCode);
        Assert.Equal("Não achei, nessa conta, um débito do mesmo valor até 5 dias antes ou depois da aplicação. Escolha outra conta, ou resolva pela aplicação na conta de origem.",
            (await JsonAsync(semDebito)).GetProperty("title").GetString());
        var r = await c.Ana.PostAsJsonAsync("/api/v1/contas", new { tipo = "DINHEIRO", apelido = "Carteira", saldoInicialCentavos = 0L, saldoInicialEm = "2026-01-01" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var carteira = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM contas.contas WHERE apelido = 'Carteira'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = carteira })).StatusCode);

        Assert.Equal($"SISTEMA|TRANSFERENCIA|-100000|{carteira};SISTEMA|TRANSFERENCIA|100000|{grupo}", await EscalarAsync<string>(c.Banco,
            "SELECT string_agg(origem || '|' || natureza || '|' || valor_centavos || '|' || conta_id, ';' ORDER BY valor_centavos) " +
            "FROM lancamentos.transacoes WHERE id_externo LIKE 'aporte:%'"));
        Assert.Equal(1L, await EscalarAsync<long>(c.Banco, "SELECT count(DISTINCT grupo_id) FROM lancamentos.transacoes WHERE id_externo LIKE 'aporte:%'"));
        await SincronizarOkAsync(c, item);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, "SELECT count(*) FROM lancamentos.itens_a_conferir WHERE estado = 'ABERTO'"));
    }

    /// <summary>B1: com o saldo inicial já no alvo (o ajuste caiu antes de fechar o item), "é rendimento" é recusado e não lança.</summary>
    [Fact]
    public async Task Rendimento_depois_do_ajuste_ja_aplicado_e_recusado()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await GrupoSemPartidaAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        var acumulada = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir");
        await ExecutarAsync(c.Banco, $"UPDATE contas.contas SET saldo_inicial_centavos = 2510050 WHERE id = '{grupo}'");

        var r = await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "RENDIMENTO" });

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'"));
        Assert.Equal("RESOLVIDO|AJUSTAR_SALDO_INICIAL", await EscalarAsync<string>(c.Banco, "SELECT estado || '|' || resolucao FROM lancamentos.itens_a_conferir"));
    }

    /// <summary>D4: ajustar o saldo inicial de um grupo arquivado é recusado (409) e o item continua aberto.</summary>
    [Fact]
    public async Task Ajustar_o_saldo_inicial_de_grupo_arquivado_e_recusado()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await GrupoSemPartidaAsync(c);
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        var acumulada = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir");
        await ExecutarAsync(c.Banco, $"UPDATE contas.contas SET arquivada = true WHERE id = '{grupo}'");

        var r = await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "AJUSTAR_SALDO_INICIAL" });

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal(2_500_050, await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'"));
        Assert.Equal("ABERTO", await EscalarAsync<string>(c.Banco, "SELECT estado FROM lancamentos.itens_a_conferir"));
    }

    /// <summary>Testador do E6b, Bloqueia 1: aporte com débito de antes do saldo inicial entra no saldo do grupo (não vira rendimento).</summary>
    [Fact]
    public async Task Aporte_com_debito_anterior_ao_saldo_inicial_entra_no_saldo_do_grupo()
    {
        await using var c = await IniciarAsync();
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-03", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var aporte = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{aporte}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'RECEITA'"));
        Assert.Equal("2026-11-05", await EscalarAsync<string>(c.Banco,
            $"SELECT data::text FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'TRANSFERENCIA'"));
    }

    // ------------------------------------------------------------------ Revisão do E6b, rodada 2

    /// <summary>B1: resgate de antes do nascimento do grupo, resolvido no grupo, fica antes do saldo inicial (já estava nele).</summary>
    [Fact]
    public async Task Resgate_de_antes_do_nascimento_nao_vira_rendimento()
    {
        await using var c = await IniciarAsync();
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-resgate", "2026-11-03", 50_000, tipo: "CREDIT", descricao: "RESGATE CDB", categoria: "03060000"));
        var (item, _, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        var resgate = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{resgate}/resolucao", new { opcao = "RESGATE", contaId = grupo })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal("2026-11-03", await EscalarAsync<string>(c.Banco,
            $"SELECT data::text FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'TRANSFERENCIA'"));
        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'RECEITA'"));
    }

    /// <summary>B2: com um aporte antigo do mesmo valor já no grupo, a aplicação nova pareia com o débito novo (não com o antigo).</summary>
    [Fact]
    public async Task Aplicacao_nova_prefere_o_debito_novo_ao_aporte_antigo()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(1);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aporte-antigo", "2026-11-06", -50_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_050_000));
        await SincronizarOkAsync(c, item);
        var antigo = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{antigo}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(4);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-debito-novo", "2026-11-10", -50_000, descricao: "TED SINTETICA"));
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 50_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var nova = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = await ContaAsync(c, Corrente.Id) })).StatusCode);

        Assert.Equal("TRANSFERENCIA", await EscalarAsync<string>(c.Banco, "SELECT natureza FROM lancamentos.transacoes WHERE id_externo = 'tx-debito-novo'"));
        Assert.Equal("2|100000", await EscalarAsync<string>(c.Banco,
            $"SELECT count(*) || '|' || sum(valor_centavos) FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'TRANSFERENCIA'"));
    }

    /// <summary>D4: "ajustar" e "é rendimento" ao mesmo tempo na diferença acumulada: só um vale.</summary>
    [Fact]
    public async Task Ajustar_e_rendimento_ao_mesmo_tempo_so_um_vale()
    {
        await using var c = await IniciarAsync();
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await ExecutarAsync(c.Banco, "UPDATE integracoes.vinculos SET partida_em = NULL WHERE tipo = 'INVESTIMENTO'");
        c.Pluggy.AtualizarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-1", "FIXED_INCOME", "CDB", "CDB 110%", 2_010_000));
        await SincronizarOkAsync(c, item);
        var acumulada = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir");

        var respostas = await Task.WhenAll(
            c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "AJUSTAR_SALDO_INICIAL" }),
            c.Bruno.PostAsJsonAsync($"/api/v1/a-conferir/{acumulada}/resolucao", new { opcao = "RENDIMENTO" }));

        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], respostas.Select(x => x.StatusCode).OrderBy(x => x).ToArray());

        var ajustou = await EscalarAsync<long>(c.Banco, $"SELECT saldo_inicial_centavos FROM contas.contas WHERE id = '{grupo}'") == 2_510_050;
        var rendeu = await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}'") == 1;
        Assert.True(ajustou ^ rendeu, $"ajustou={ajustou}, rendeu={rendeu}");
    }

    // ------------------------------------------------------------------ Revisão do E6b, rodada 3

    /// <summary>B1: aporte de antes do nascimento resolvido antes de a aplicação nova aparecer: ao vincular, a perna vai para o saldo inicial.</summary>
    [Fact]
    public async Task Aporte_anterior_resolvido_antes_da_aplicacao_nova_nao_vira_rendimento()
    {
        await using var c = await IniciarAsync();
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aplicacao", "2026-11-03", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        var aporte = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APORTE_OU_RESGATE'");
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{aporte}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var nova = await EscalarAsync<Guid>(c.Banco, "SELECT id FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{nova}/resolucao", new { opcao = "APORTE", contaId = await ContaAsync(c, Corrente.Id) })).StatusCode);
        await SincronizarOkAsync(c, item);

        Assert.Equal(0L, await EscalarAsync<long>(c.Banco, $"SELECT count(*) FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'RECEITA'"));
        Assert.Equal("2026-11-05", await EscalarAsync<string>(c.Banco,
            $"SELECT data::text FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'TRANSFERENCIA'"));
    }

    /// <summary>B2: o aporte de antes do nascimento (já no saldo inicial) não fecha uma aplicação nova de mesmo valor semanas depois.</summary>
    [Fact]
    public async Task Aporte_anterior_nao_fecha_aplicacao_nova_distante()
    {
        await using var c = await IniciarAsync();
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aporte-a", "2026-11-03", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        var (item, itemPluggy, grupo) = await NascerComGrupoAsync(c);
        await SincronizarOkAsync(c, item);
        c.Relogio.Agora = c.Relogio.Agora.AddDays(6);
        c.Pluggy.CadastrarTransacao(Corrente.Id, Tx("tx-aporte-b", "2026-11-10", -100_000, descricao: "APLICACAO CDB", categoria: "03000000"));
        c.Pluggy.CadastrarInvestimento(itemPluggy, new InvestimentoPluggy("cdb-sintetico-3", "FIXED_INCOME", "CDB", "CDB 130%", 100_000));
        await ConfirmarGrupoAsync(c, item, terceiro: "cdb-sintetico-3");
        await SincronizarOkAsync(c, item);
        var a = await EscalarAsync<Guid>(c.Banco,
            "SELECT i.id FROM lancamentos.itens_a_conferir i JOIN lancamentos.transacoes t ON t.id = i.transacao_id WHERE t.id_externo = 'tx-aporte-a'");

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.Ana.PostAsJsonAsync($"/api/v1/a-conferir/{a}/resolucao", new { opcao = "APORTE", contaId = grupo })).StatusCode);

        Assert.Equal("ABERTO", await EscalarAsync<string>(c.Banco, "SELECT estado FROM lancamentos.itens_a_conferir WHERE tipo = 'APLICACAO_NOVA'"));
        Assert.Equal("2026-11-03", await EscalarAsync<string>(c.Banco,
            $"SELECT data::text FROM lancamentos.transacoes WHERE conta_id = '{grupo}' AND natureza = 'TRANSFERENCIA'"));
    }
}
