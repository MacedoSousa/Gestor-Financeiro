/**
 * Cor, inicial e nome de quem lançou (WR-042). A cor nunca é o único sinal: a inicial e o nome vão junto.
 * A cor de cada cônjuge não depende de quem entrou: a pessoa de menor usuarioId fica com "pessoa-a" nos dois aparelhos.
 */
export type ClasseDaPessoa = "pessoa-a" | "pessoa-b" | "conjunta";
export type Pessoa = { nome: string; inicial: string; classe: ClasseDaPessoa };

type Casal = { usuarioId: string; apelido: string; usuarioIdDoConjuge: string | null; apelidoDoConjuge: string };

export const CONJUNTA = "Conjunta";

export function inicial(nome: string): string {
  return nome.trim().charAt(0).toLocaleUpperCase("pt-BR") || "?";
}

/** Apelido que fica com a cor "pessoa-a". */
export function apelidoDaPessoaA(casal: Casal): string {
  if (!casal.usuarioIdDoConjuge) return casal.apelido;
  return casal.usuarioId <= casal.usuarioIdDoConjuge ? casal.apelido : casal.apelidoDoConjuge;
}

/** `quem` vem da API: o apelido do titular da conta ou "Conjunta". */
export function pessoaDe(quem: string, casal?: Casal | null): Pessoa {
  if (quem === CONJUNTA) return { nome: CONJUNTA, inicial: "C", classe: "conjunta" };
  const classe: ClasseDaPessoa = !casal || quem === apelidoDaPessoaA(casal) ? "pessoa-a" : "pessoa-b";
  return { nome: quem, inicial: inicial(quem), classe };
}
