import { Link } from "react-router";
import { n } from "../../api/formulario";
import type { AindaDaParaGastar, VisaoGeral } from "../../api/painel";
import { formatarReais, formatarReaisInteiros } from "../../lib/dinheiro";
import { ErroDeSecao } from "./Secao";

const dia = (iso: string) => Number(iso.slice(8, 10));

/** A frase do topo: responde "quanto ainda dá para gastar?". Todo valor vem da API; o front só escreve. */
function Frase({ d }: { d: AindaDaParaGastar }) {
  const restante = d.restanteCentavos == null ? 0 : n(d.restanteCentavos);
  if (d.situacao === "SEM_TETO")
    return (
      <>
        <h1 className="frase">Sem teto de gastos neste mês.</h1>
        <p className="frase-sub">
          Defina tetos para ver quanto ainda dá para gastar. <Link to="/orcamento">Definir tetos</Link>
        </p>
      </>
    );
  if (d.situacao === "PASSOU")
    return (
      <>
        <h1 className="frase">
          Passou <span className="num tom-perigo">{formatarReais(Math.abs(restante))}</span> do teto este mês.
        </h1>
        {d.tetoCentavos != null && (
          <p className="frase-sub">
            Vocês gastaram <span className="num">{formatarReais(n(d.usadoCentavos))}</span> de{" "}
            <span className="num">{formatarReais(n(d.tetoCentavos))}</span>.
          </p>
        )}
      </>
    );
  if (d.situacao === "ESGOTADO")
    return (
      <>
        <h1 className="frase">O teto do mês foi atingido.</h1>
        <p className="frase-sub">Ainda dá para gastar <span className="num">{formatarReais(0)}</span> até o dia {dia(d.fimDoMes)}.</p>
      </>
    );
  return (
    <>
      <h1 className="frase">
        Ainda dá para gastar <span className="num">{formatarReais(restante)}</span> até o dia {dia(d.fimDoMes)}.
      </h1>
      <p className="frase-sub">
        {d.tetoCentavos != null && (
          <>
            Vocês gastaram <span className="num">{formatarReais(n(d.usadoCentavos))}</span> de{" "}
            <span className="num">{formatarReais(n(d.tetoCentavos))}</span>.{" "}
          </>
        )}
        {d.porDiaCentavos != null && (
          <>
            Dá cerca de <span className="num">{formatarReaisInteiros(n(d.porDiaCentavos))}</span> por dia.
          </>
        )}
      </p>
    </>
  );
}

/** Régua do mês: o gasto (percentual da API) contra a marca de hoje. */
function Regua({ visao, d }: { visao: VisaoGeral; d: AindaDaParaGastar }) {
  if (d.percentualUsado == null) return null;
  const usado = n(d.percentualUsado);
  const largura = Math.min(Math.max(usado, 0), 100);
  const hoje = Number(visao.diaDoMes);
  const diasNoMes = Number(visao.diasNoMes);
  // Posição da marca de hoje na régua (só desenho; nenhum valor de dinheiro sai daqui).
  const marca = diasNoMes > 0 ? Math.min((hoje / diasNoMes) * 100, 100) : 0;
  return (
    <section className="regua" aria-label="Gasto do mês comparado ao dia de hoje">
      <div className="regua-barra" aria-hidden="true">
        <div className={`regua-gasto${d.situacao === "PASSOU" ? " passou" : ""}`} style={{ width: `${largura}%` }} />
        <div className="regua-hoje" style={{ left: `${marca}%` }} />
      </div>
      <div className="regua-legenda">
        <span>dia 1</span>
        <span>
          <b>Hoje, dia {hoje}</b> · {usado}% do teto usado
        </span>
        <span>dia {diasNoMes}</span>
      </div>
    </section>
  );
}

export function FraseDoMes({ visao, tentando, aoTentarDeNovo }: { visao: VisaoGeral; tentando: boolean; aoTentarDeNovo: () => void }) {
  const secao = visao.aindaDaParaGastar;
  if (secao.erro !== null || secao.dados === null)
    return (
      <section aria-label="Quanto ainda dá para gastar">
        <h1 className="frase">Visão geral</h1>
        <ErroDeSecao tentando={tentando} aoTentarDeNovo={aoTentarDeNovo} />
      </section>
    );
  const d = secao.dados;
  const vencida = d.faturaVencidaCentavos == null ? 0 : n(d.faturaVencidaCentavos);
  return (
    <section className="frase-do-mes" aria-label="Quanto ainda dá para gastar">
      <Frase d={d} />
      {vencida > 0 && (
        <p className="aviso-linha" role="status">
          Há fatura vencida: <span className="num">{formatarReais(vencida)}</span>
        </p>
      )}
      <Regua visao={visao} d={d} />
    </section>
  );
}
