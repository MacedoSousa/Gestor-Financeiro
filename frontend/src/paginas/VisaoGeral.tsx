import { useEffect, useRef, useState } from "react";
import { Link } from "react-router";
import { useContas } from "../api/contas";
import { textoDoPatrimonioDosInvestimentos } from "../lib/conexoes";
import { useCategorias } from "../api/lancamentos";
import { useVisaoGeral } from "../api/painel";
import { nomeDoMes } from "../lib/mes";
import { LancamentoRapido } from "./lancamentos/LancamentoRapido";
import { CartoesDoTopo } from "./visao-geral/CartoesDoTopo";
import { FraseDoMes } from "./visao-geral/FraseDoMes";
import { GraficoDoPatrimonio } from "./visao-geral/GraficoDoPatrimonio";
import { MetasDoPainel } from "./visao-geral/MetasDoPainel";
import { OrcamentoDoPainel } from "./visao-geral/OrcamentoDoPainel";
import { Esqueleto, Secao } from "./visao-geral/Secao";
import { UltimosLancamentos } from "./visao-geral/UltimosLancamentos";
import { Vencimentos } from "./visao-geral/Vencimentos";

function NovoLancamento({ aoFechar }: { aoFechar: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const contas = useContas();
  const categorias = useCategorias();
  useEffect(() => {
    const d = ref.current;
    if (d && !d.open) d.showModal();
  }, []);
  const temConta = contas.data?.some((c) => !c.arquivada) ?? false;
  return (
    <dialog ref={ref} className="dialogo dialogo-largo" aria-label="Novo lançamento" onCancel={aoFechar} onClose={aoFechar}>
      {(contas.isError || categorias.isError) && <p role="alert" className="alerta-form">Não foi possível carregar contas e categorias. Tente de novo.</p>}
      {(contas.isPending || categorias.isPending) && <p className="subtitulo">Carregando…</p>}
      {contas.data && !temConta && (
        <p className="cartao-nota">
          Cadastre uma conta antes de lançar. <Link to="/contas">Ir para contas e cartões</Link>
        </p>
      )}
      {contas.data && temConta && categorias.data && <LancamentoRapido contas={contas.data} categorias={categorias.data} />}
      <button type="button" className="botao-secundario" onClick={() => ref.current?.close()}>
        Fechar
      </button>
    </dialog>
  );
}

export function VisaoGeral() {
  const consulta = useVisaoGeral();
  // D21: o grupo de investimento entra no patrimônio a partir da data em que foi confirmado.
  const contas = useContas();
  const notaDosInvestimentos = textoDoPatrimonioDosInvestimentos(contas.data ?? []);
  const [novo, setNovo] = useState(false);
  const v = consulta.data;
  const tentando = consulta.isFetching;
  const refazer = () => void consulta.refetch();
  const base = { tentando, aoTentarDeNovo: refazer };

  return (
    <>
      <header className="topo-pagina">
        <span className="topo-mes">
          {v ? `${nomeDoMes(v.mes)} · dia ${Number(v.diaDoMes)} de ${Number(v.diasNoMes)}` : "Visão geral"}
        </span>
        <button type="button" className="botao-primario" onClick={() => setNovo(true)}>
          Novo lançamento
        </button>
      </header>

      {consulta.isPending && (
        <div aria-busy="true" aria-label="Carregando a visão geral">
          <div className="grade-kpi">
            {[0, 1, 2, 3].map((i) => (
              <div key={i} className="cartao">
                <Esqueleto linhas={3} />
              </div>
            ))}
          </div>
        </div>
      )}

      {consulta.isError && (
        <div role="alert" className="erro-secao erro-pagina">
          <span>{consulta.error.message}</span>
          <button type="button" className="botao-secundario" disabled={tentando} onClick={refazer}>
            Tentar de novo
          </button>
        </div>
      )}

      {v && (
        <>
          {v.avisosDeFatura.erro !== null || v.avisosDeFatura.dados === null ? (
            <div role="alert" className="faixa-aviso">
              <span>Não foi possível carregar</span>
              <button type="button" className="botao-secundario" disabled={tentando} onClick={refazer}>
                Tentar de novo
              </button>
            </div>
          ) : (
            v.avisosDeFatura.dados.map((a) => (
              <p key={a.contaId} role="status" className="faixa-aviso">
                {a.texto}
              </p>
            ))
          )}

          <FraseDoMes visao={v} {...base} />

          <div className="grade-painel">
            <div className="grade-coluna">
              <Secao className="secao-aberta" titulo="Últimos lançamentos" secao={v.ultimosLancamentos} {...base} acao={<Link to="/lancamentos">Ver todos</Link>}>
                {(d) => <UltimosLancamentos dados={d} hoje={v.hoje} />}
              </Secao>
              <Secao className="secao-aberta" titulo="Orçamento do mês" secao={v.orcamento} {...base} acao={<Link to="/orcamento">Ajustar</Link>}>
                {(d) => <OrcamentoDoPainel dados={d} />}
              </Secao>
            </div>
            <div className="grade-coluna">
              <Secao className="secao-aberta" titulo="Vencem logo" secao={v.vencimentos} {...base}>
                {(d) => <Vencimentos dados={d} />}
              </Secao>
              <Secao className="secao-aberta" titulo="Metas" secao={v.metas} {...base} acao={<Link to="/metas">Abrir metas</Link>}>
                {(d) => <MetasDoPainel dados={d} />}
              </Secao>
            </div>
          </div>

          <CartoesDoTopo visao={v} {...base} notaDosInvestimentos={notaDosInvestimentos} />

          <Secao className="secao-aberta" titulo="Patrimônio em 12 meses" secao={v.patrimonioEm12Meses} {...base}>
            {(d) => (
              <>
                <GraficoDoPatrimonio dados={d} />
                {notaDosInvestimentos && <p className="cartao-nota">{notaDosInvestimentos}</p>}
              </>
            )}
          </Secao>
        </>
      )}

      {novo && <NovoLancamento aoFechar={() => setNovo(false)} />}
    </>
  );
}
