import { describe, expect, it } from "vitest";
import { ErroDeApi } from "./autenticacao";
import { chamarFormulario } from "./formulario";

const resposta = (status: number, corpo: unknown) => () => Promise.resolve({ error: corpo, response: new Response(null, { status }) });

async function mensagem(status: number, corpo: unknown): Promise<string> {
  try {
    await chamarFormulario(resposta(status, corpo), "genérica");
    return "sem erro";
  } catch (e) {
    return e instanceof ErroDeApi ? e.message : "outro erro";
  }
}

describe("títulos da API que vão para a tela", () => {
  it("os fixos da etapa 3 passam", async () => {
    expect(await mensagem(409, { title: "Arquive antes as contas que vêm deste banco." })).toBe("Arquive antes as contas que vêm deste banco.");
    expect(await mensagem(409, { title: "Esta conta vem do banco. O saldo inicial é calculado." })).toBe(
      "Esta conta vem do banco. O saldo inicial é calculado.",
    );
    expect(await mensagem(409, { title: "A conta escolhida já não existe. Atualize a página." })).toBe(
      "A conta escolhida já não existe. Atualize a página.",
    );
    expect(await mensagem(409, { title: "Esta aplicação já está em outro grupo." })).toBe("Esta aplicação já está em outro grupo.");
  });

  it("os da revisão em lote e da D23 passam", async () => {
    const d23 = "Pagamento de fatura e transferência entre as contas de vocês são reconhecidos sozinhos ou vão para “A conferir”; não entram no orçamento.";
    expect(await mensagem(400, { title: d23 })).toBe(d23);
    expect(await mensagem(409, { title: "Algum lançamento do lote já foi revisado. Atualize a página." })).toBe(
      "Algum lançamento do lote já foi revisado. Atualize a página.",
    );
  });

  it("os de “A conferir” (E6) passam", async () => {
    for (const titulo of [
      "O outro lado ainda não veio do banco nessa conta. Tente depois da próxima sincronização.",
      "Há mais de um lançamento que pode ser o outro lado nessa conta. Resolva pelo extrato.",
      "Este lançamento já não está disponível. Atualize a página.",
      "Não achei, nessa conta, um débito do mesmo valor até 5 dias antes ou depois da aplicação. Escolha outra conta, ou resolva pela aplicação na conta de origem.",
      "Este item já foi resolvido. Atualize a página.",
      "O grupo foi arquivado ou não vem mais do banco. Atualize a página.",
      "O saldo inicial deste grupo já foi ajustado com esta diferença. Atualize a página.",
    ])
      expect(await mensagem(409, { title: titulo })).toBe(titulo);
  });

  it("os do banco escolhido pelo código (D18) passam", async () => {
    expect(await mensagem(409, { title: "Escolha o banco desta conexão antes de ver as contas." })).toBe(
      "Escolha o banco desta conexão antes de ver as contas.",
    );
    expect(await mensagem(409, { title: "O banco desta conexão já foi escolhido." })).toBe("O banco desta conexão já foi escolhido.");
  });

  it("o do ajuste do dia em outra categoria passa com o nome da categoria (D24)", async () => {
    const t = "O ajuste deste dia já está em “Casa e contas”. Escolha a mesma, ou mude a categoria do ajuste em Lançamentos.";
    expect(await mensagem(409, { title: t })).toBe(t);
    expect(await mensagem(409, { title: "O ajuste deste dia já está em “x”. Outra coisa." })).toBe("genérica");
  });

  it("os com nome passam só no formato exato", async () => {
    expect(await mensagem(409, { title: "Esta conta já vem da conexão de Ana." })).toBe("Esta conta já vem da conexão de Ana.");
    expect(await mensagem(409, { title: "Não deu para ligar o grupo CDBs Casa à meta escolhida." })).toBe(
      "Não deu para ligar o grupo CDBs Casa à meta escolhida.",
    );
    expect(await mensagem(409, { title: "Esta conta já vem da conexão de Ana. E outra coisa." })).toBe("genérica");
  });

  it("título desconhecido vira a genérica", async () => {
    expect(await mensagem(500, { title: "System.InvalidOperationException: detalhe" })).toBe("genérica");
  });
});
