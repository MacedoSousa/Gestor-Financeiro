import { useEu } from "../api/autenticacao";
import { pessoaDe } from "../lib/pessoas";

/** Bolinha com a inicial na cor da pessoa. Com `comNome`, o nome aparece ao lado; sem ele, vira o nome acessível. */
export function Pessoa({ quem, comNome = false }: { quem: string; comNome?: boolean }) {
  const eu = useEu();
  const p = pessoaDe(quem, eu.data);
  if (comNome)
    return (
      <span className="pessoa-com-nome">
        <span className={`pessoa ${p.classe}`} aria-hidden="true">
          {p.inicial}
        </span>
        {p.nome}
      </span>
    );
  return (
    <span className={`pessoa ${p.classe}`} role="img" aria-label={p.nome} title={p.nome}>
      {p.inicial}
    </span>
  );
}
