import { useEffect, useState } from "react";
import { Link } from "react-router";
import { useEu } from "../api/autenticacao";
import { useContas } from "../api/contas";
import { n } from "../api/formulario";
import { hojeIso, useCategorias, useExtrato, type FiltroDoExtrato, type Lancamento } from "../api/lancamentos";
import { useARevisar } from "../api/revisao";
import { formatarReais } from "../lib/dinheiro";
import { contasParaLancar, edicaoEmContaLigada } from "../lib/lancamentos";
import { agruparPorDia, nomeDoMes, rotuloDoDia, somarMeses } from "../lib/mes";
import { pessoaDe } from "../lib/pessoas";
import { Pessoa } from "../componentes/Pessoa";
import { EditarLancamento } from "./lancamentos/EditarLancamento";
import { LancamentoRapido } from "./lancamentos/LancamentoRapido";

type Titular = FiltroDoExtrato["titular"];

const ORIGENS: Record<string, { rotulo: string; classe: string }> = {
  MANUAL: { rotulo: "Manual", classe: "selo-manual" },
  OPEN_FINANCE: { rotulo: "Open Finance", classe: "selo-open-finance" },
  WHATSAPP: { rotulo: "WhatsApp", classe: "selo-whatsapp" },
  SISTEMA: { rotulo: "Sistema", classe: "selo-manual" },
};

function Valor({ l }: { l: Lancamento }) {
  const centavos = n(l.valorCentavos);
  const sinal = centavos < 0 ? "−" : "+";
  const classe = l.natureza === "TRANSFERENCIA" ? "valor-neutro" : centavos > 0 ? "valor-positivo" : "";
  return (
    <span className={`linha-valor num ${classe}`}>
      {sinal} {formatarReais(Math.abs(centavos))}
    </span>
  );
}

function Categoria({ l }: { l: Lancamento }) {
  if (l.natureza === "TRANSFERENCIA") return <span className="pilula-cat">Transferência</span>;
  // Veio do banco e o casal ainda não conferiu: fora do orçamento até revisar (D14).
  if (l.revisao === "A_REVISAR")
    return (
      <span className="pilula-cat revisar">
        A revisar{l.categoria && <> · {l.categoria.nome}?</>}
      </span>
    );
  if (!l.categoria) return <span className="pilula-cat">Sem categoria</span>;
  return (
    <span className="pilula-cat">
      {l.categoria.nome}
      {l.categoria.arquivada && " (arquivada)"}
    </span>
  );
}

export function Lancamentos() {
  const eu = useEu();
  const contas = useContas();
  const categorias = useCategorias();
  const aRevisar = useARevisar();
  const haARevisar = (aRevisar.data?.length ?? 0) > 0;
  const [mes, setMes] = useState(() => hojeIso().slice(0, 7));
  const [titular, setTitular] = useState<Titular>();
  const [origem, setOrigem] = useState<"MANUAL" | "OPEN_FINANCE">();
  const [busca, setBusca] = useState("");
  const [q, setQ] = useState("");
  const [editando, setEditando] = useState<Lancamento | null>(null);

  // Espera a pessoa parar de digitar antes de buscar.
  useEffect(() => {
    const t = setTimeout(() => setQ(busca.trim()), 300);
    return () => clearTimeout(t);
  }, [busca]);

  const extrato = useExtrato({ mes, titular, origem, q });
  const alternarOrigem = (o: "MANUAL" | "OPEN_FINANCE") => setOrigem((atual) => (atual === o ? undefined : o));
  const total = extrato.data ? n(extrato.data.total) : null;
  const filtrosDeTitular: ReadonlyArray<{ valor: Titular; rotulo: string; classe?: string }> = [
    { valor: undefined, rotulo: "Todos" },
    { valor: "eu", rotulo: eu.data?.apelido ?? "Eu", classe: eu.data ? pessoaDe(eu.data.apelido, eu.data).classe : undefined },
    {
      valor: "conjuge",
      rotulo: eu.data?.apelidoDoConjuge || "Cônjuge",
      classe: eu.data?.apelidoDoConjuge ? pessoaDe(eu.data.apelidoDoConjuge, eu.data).classe : undefined,
    },
    { valor: "conjunta", rotulo: "Conjunta", classe: "conjunta" },
  ];
  const hoje = hojeIso();

  return (
    <>
      <header className="cabecalho-pagina">
        <div className="cabecalho-titulo">
          <div className="mes-navegacao">
            <button type="button" className="botao-icone" aria-label="Mês anterior" onClick={() => setMes((m) => somarMeses(m, -1))}>
              ‹
            </button>
            <span className="subtitulo" aria-live="polite">
              {nomeDoMes(mes)}
              {total !== null && ` · ${total} ${total === 1 ? "lançamento" : "lançamentos"}`}
            </span>
            <button type="button" className="botao-icone" aria-label="Próximo mês" onClick={() => setMes((m) => somarMeses(m, 1))}>
              ›
            </button>
          </div>
          <h1 className="titulo">Lançamentos</h1>
        </div>
        <div className="filtros" role="group" aria-label="Filtros">
          {filtrosDeTitular.map((f) => (
            <button key={f.rotulo} type="button" className="filtro" aria-pressed={titular === f.valor} onClick={() => setTitular(f.valor)}>
              {f.classe && <i className={`ponto-pessoa ${f.classe}`} aria-hidden="true" />}
              {f.rotulo}
            </button>
          ))}
          <span className="filtro-divisor" aria-hidden="true" />
          <button type="button" className="filtro" aria-pressed={origem === "OPEN_FINANCE"} onClick={() => alternarOrigem("OPEN_FINANCE")}>
            Open Finance
          </button>
          <button type="button" className="filtro" disabled title="Em breve">
            WhatsApp
          </button>
          <button type="button" className="filtro" aria-pressed={origem === "MANUAL"} onClick={() => alternarOrigem("MANUAL")}>
            Manual
          </button>
        </div>
      </header>

      {haARevisar && (
        <p className="faixa-aviso">
          Há lançamentos do banco a conferir: eles só entram no orçamento depois. <Link to="/lancamentos/revisar">Conferir agora</Link>
        </p>
      )}

      <div className="duas-colunas">
        <section className="coluna-extrato" aria-label="Extrato">
          <div className="busca">
            <label className="campo-rotulo" htmlFor="busca-extrato">
              Buscar no mês
            </label>
            <input
              id="busca-extrato"
              className="entrada"
              type="search"
              value={busca}
              autoComplete="off"
              placeholder="descrição ou contraparte"
              onChange={(e) => setBusca(e.target.value)}
            />
          </div>
          {extrato.isError && (
            <p role="alert" className="alerta-form margem">
              {extrato.error.message}
            </p>
          )}
          <div className="extrato">
            {extrato.data &&
              agruparPorDia(extrato.data.lancamentos).map((g) => (
                <section key={g.data} className="dia" aria-label={rotuloDoDia(g.data, hoje)}>
                  <h2 className="dia-cab">{rotuloDoDia(g.data, hoje)}</h2>
                  <ul className="lista-dia">
                    {g.itens.map((l) => {
                      const origem = ORIGENS[l.origem] ?? { rotulo: l.origem, classe: "selo-manual" };
                      return (
                        <li key={l.id} className={`linha-lista linha-extrato${l.revisao === "A_REVISAR" ? " pendente" : ""}`}>
                          <Pessoa quem={l.quem} />
                          <span className="linha-desc">
                            <button type="button" className="botao-linha" onClick={() => setEditando(l)}>
                              {l.descricao}
                            </button>
                            <small>
                              {l.conta.apelido}
                              {l.parcela != null && ` · parcela ${l.parcela}/${l.parcelas}`}
                              {" · "}
                              <span className={`selo ${origem.classe}`}>{origem.rotulo}</span>
                              {l.confirmacao === "A_CONFIRMAR" && (
                                <span className="selo selo-a-confirmar" title="Pendente no banco: pode mudar ou sumir até ser lançada.">
                                  a confirmar
                                </span>
                              )}
                            </small>
                          </span>
                          <Categoria l={l} />
                          <Valor l={l} />
                        </li>
                      );
                    })}
                  </ul>
                </section>
              ))}
            {extrato.data && extrato.data.lancamentos.length === 0 && (
              <p className="cartao-nota margem">{q ? "Nada encontrado neste mês." : "Nenhum lançamento neste mês."}</p>
            )}
            {extrato.isPending && <p className="cartao-nota margem">Carregando…</p>}
          </div>
        </section>

        <aside className="coluna-lateral">
          {contas.isError && <p className="alerta-form">{contas.error.message}</p>}
          {categorias.isError && <p className="alerta-form">{categorias.error.message}</p>}
          {contas.data && contasParaLancar(contas.data).length === 0 && (
            <section className="cartao">
              <h2 className="cartao-titulo">Lançamento rápido</h2>
              <p className="cartao-nota">
                {contas.data.some((c) => !c.arquivada && c.ligada)
                  ? "As contas que vêm do banco recebem os lançamentos sozinhas. Para lançar à mão, cadastre uma conta manual (dinheiro, por exemplo). "
                  : "Cadastre uma conta antes de lançar. "}
                <Link to="/contas">Ir para contas e cartões</Link>
              </p>
            </section>
          )}
          {contas.data && contasParaLancar(contas.data).length > 0 && categorias.data && (
            <LancamentoRapido contas={contasParaLancar(contas.data)} categorias={categorias.data} />
          )}
        </aside>
      </div>

      {editando && categorias.data && (
        <EditarLancamento
          key={editando.id}
          lancamento={editando}
          categorias={categorias.data}
          emContaLigada={edicaoEmContaLigada(editando, contas.data)}
          aoFechar={() => setEditando(null)}
        />
      )}
    </>
  );
}
