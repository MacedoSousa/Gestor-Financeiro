import { n } from "../../api/formulario";
import type { UltimoLancamento } from "../../api/painel";
import { formatarReais } from "../../lib/dinheiro";
import { diaDoLancamento, rotuloDaOrigem } from "../../lib/painel";
import { Pessoa } from "../../componentes/Pessoa";

export function UltimosLancamentos({ dados, hoje }: { dados: UltimoLancamento[]; hoje: string }) {
  if (dados.length === 0) return <p className="cartao-nota">Nenhum lançamento ainda</p>;
  return (
    <ul className="lista-dia">
      {dados.map((l) => {
        const centavos = n(l.valorCentavos);
        const classe = l.natureza === "TRANSFERENCIA" ? "valor-neutro" : centavos > 0 ? "valor-positivo" : "";
        const sinal = centavos < 0 ? "−" : centavos > 0 ? "+" : "";
        return (
          <li key={l.id} className="linha-lista">
            <Pessoa quem={l.quem} />
            <span className="linha-desc">
              {l.descricao}
              <small>
                {l.categoria?.nome ?? (l.natureza === "TRANSFERENCIA" ? "Transferência" : "Sem categoria")} · {diaDoLancamento(l.data, hoje)} ·{" "}
                {l.conta.apelido} · {rotuloDaOrigem(l.origem)}
              </small>
            </span>
            <span className={`linha-valor num ${classe}`}>
              {sinal} {formatarReais(Math.abs(centavos))}
            </span>
          </li>
        );
      })}
    </ul>
  );
}
