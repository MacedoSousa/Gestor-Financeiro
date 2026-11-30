/**
 * Tema visual escolhido no aparelho (WR-042). Não é dado financeiro: só o nome do tema fica no localStorage.
 * Sem escolha, o CSS segue `prefers-color-scheme` (escuro = chocolate).
 */
export const TEMAS = [
  { id: "nogueira", rotulo: "Nogueira e areia" },
  { id: "cafe", rotulo: "Café com creme" },
  { id: "chocolate", rotulo: "Chocolate (escuro)" },
] as const;

export type Tema = (typeof TEMAS)[number]["id"];

export const CHAVE_DO_TEMA = "gf-tema";

type Armazem = Pick<Storage, "getItem" | "setItem" | "removeItem">;

export function ehTema(valor: unknown): valor is Tema {
  return TEMAS.some((t) => t.id === valor);
}

/** A escolha salva, ou null (automático). Armazém indisponível (aba privada, bloqueio) também é automático. */
export function lerTema(armazem: Armazem | null | undefined): Tema | null {
  try {
    const valor = armazem?.getItem(CHAVE_DO_TEMA);
    return ehTema(valor) ? valor : null;
  } catch {
    return null;
  }
}

/** Salva a escolha; null volta ao automático. Falha ao gravar não impede a troca na tela. */
export function salvarTema(tema: Tema | null, armazem: Armazem | null | undefined): void {
  try {
    if (tema) armazem?.setItem(CHAVE_DO_TEMA, tema);
    else armazem?.removeItem(CHAVE_DO_TEMA);
  } catch {
    // Sem armazém: vale só nesta visita.
  }
}

/** Põe (ou tira) `data-tema` no elemento raiz; é o que os tokens de tokens.css leem. */
export function aplicarTema(tema: Tema | null, raiz: Pick<HTMLElement, "setAttribute" | "removeAttribute">): void {
  if (tema) raiz.setAttribute("data-tema", tema);
  else raiz.removeAttribute("data-tema");
}

export function armazemDoNavegador(): Armazem | null {
  try {
    return typeof window === "undefined" ? null : window.localStorage;
  } catch {
    return null;
  }
}
