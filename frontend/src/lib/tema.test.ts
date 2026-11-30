import { describe, expect, it } from "vitest";
import { aplicarTema, CHAVE_DO_TEMA, lerTema, salvarTema } from "./tema";
import { pessoaDe } from "./pessoas";

function memoria() {
  const m = new Map<string, string>();
  return {
    getItem: (k: string) => m.get(k) ?? null,
    setItem: (k: string, v: string) => void m.set(k, v),
    removeItem: (k: string) => void m.delete(k),
  };
}

describe("tema", () => {
  it("sem escolha é automático", () => {
    expect(lerTema(memoria())).toBeNull();
    expect(lerTema(null)).toBeNull();
  });

  it("salva, lê e volta ao automático", () => {
    const a = memoria();
    salvarTema("chocolate", a);
    expect(lerTema(a)).toBe("chocolate");
    salvarTema(null, a);
    expect(lerTema(a)).toBeNull();
  });

  it("ignora valor desconhecido e armazém que falha", () => {
    const a = memoria();
    a.setItem(CHAVE_DO_TEMA, "neon");
    expect(lerTema(a)).toBeNull();
    const quebrado = { getItem: () => { throw new Error("x"); }, setItem: () => { throw new Error("x"); }, removeItem: () => {} };
    expect(lerTema(quebrado)).toBeNull();
    expect(() => salvarTema("cafe", quebrado)).not.toThrow();
  });

  it("aplica e tira data-tema", () => {
    const attrs = new Map<string, string>();
    const raiz = { setAttribute: (k: string, v: string) => void attrs.set(k, v), removeAttribute: (k: string) => void attrs.delete(k) };
    aplicarTema("cafe", raiz);
    expect(attrs.get("data-tema")).toBe("cafe");
    aplicarTema(null, raiz);
    expect(attrs.has("data-tema")).toBe(false);
  });
});

describe("pessoaDe", () => {
  const lia = { usuarioId: "1", apelido: "Lia", usuarioIdDoConjuge: "2", apelidoDoConjuge: "Tomás" };
  const tomas = { usuarioId: "2", apelido: "Tomás", usuarioIdDoConjuge: "1", apelidoDoConjuge: "Lia" };

  it("conjunta tem cor própria", () => {
    expect(pessoaDe("Conjunta", lia)).toEqual({ nome: "Conjunta", inicial: "C", classe: "conjunta" });
  });

  it("a cor de cada um é a mesma nos dois aparelhos", () => {
    expect(pessoaDe("Lia", lia).classe).toBe("pessoa-a");
    expect(pessoaDe("Lia", tomas).classe).toBe("pessoa-a");
    expect(pessoaDe("Tomás", lia).classe).toBe("pessoa-b");
    expect(pessoaDe("Tomás", tomas)).toEqual({ nome: "Tomás", inicial: "T", classe: "pessoa-b" });
  });
});
