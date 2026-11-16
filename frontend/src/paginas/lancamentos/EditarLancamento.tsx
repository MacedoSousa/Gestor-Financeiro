import { useEffect, useRef, useState, type FormEvent } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { ErroDeApi } from "../../api/autenticacao";
import { n } from "../../api/formulario";
import {
  apagarLancamento,
  editarLancamento,
  type Categoria,
  type Escopo,
  type Lancamento,
} from "../../api/lancamentos";
import {
  centavosDeTexto,
  formatarReais,
  textoDeCentavos,
} from "../../lib/dinheiro";
import {
  categoriasDoTipo,
  ehEstorno,
  exigeEscolhaDeCategoria,
  type TipoDeEntrada,
  fimDaNotaDoImportado,
  oQueSeMudaNoImportado,
} from "../../lib/lancamentos";
import { Alerta, Campo, CampoSelecao } from "../Campo";

type Props = {
  lancamento: Lancamento;
  categorias: Categoria[];
  emContaLigada?: { travada: boolean; apagavel: boolean };
  aoFechar: () => void;
};

/**
 * Editor de um lançamento, num &lt;dialog&gt;. Parcelado pergunta o escopo; transferência muda as duas contas. Em conta ligada
 * ao banco só descrição e categoria mudam; "Apagar" só no que o casal digitou antes de ligar (`edicaoEmContaLigada`).
 */
export function EditarLancamento({
  lancamento: l,
  categorias,
  emContaLigada,
  aoFechar,
}: Props) {
  const doBanco = emContaLigada?.travada ?? false;
  const apagavel = emContaLigada?.apagavel ?? true;
  const ref = useRef<HTMLDialogElement>(null);
  const consultas = useQueryClient();
  const transferencia = l.natureza === "TRANSFERENCIA";
  // Parcela do banco vem solta (D13): não há "esta e as próximas".
  const parcelado = l.parcela != null && l.parcelas != null && !doBanco;

  const [tipo, setTipo] = useState<string>(() =>
    ehEstorno(l, categorias) ? "ESTORNO" : l.natureza,
  );
  const natureza = tipo === "ESTORNO" ? "RECEITA" : tipo;
  const [valor, setValor] = useState(() => textoDeCentavos(n(l.valorCentavos)));
  const [descricao, setDescricao] = useState(l.descricao);
  const [contraparte, setContraparte] = useState(l.contraparte ?? "");
  const [categoriaId, setCategoriaId] = useState(l.categoria?.id ?? "");
  const [data, setData] = useState(l.data);
  const [escopo, setEscopo] = useState<Escopo>("este");
  const [confirmandoApagar, setConfirmandoApagar] = useState(false);
  const [enviando, setEnviando] = useState(false);
  const [erro, setErro] = useState<string>();
  const [tentativa, setTentativa] = useState(0);

  useEffect(() => {
    const d = ref.current;
    if (d && !d.open) d.showModal();
  }, []);

  // A categoria atual continua na lista mesmo arquivada; as outras, só as ativas do tipo da natureza.
  const comAtual = categorias.map((c) =>
    c.id === l.categoria?.id ? { ...c, arquivada: false } : c,
  );
  const opcoesDeCategoria = categoriasDoTipo(
    tipo as TipoDeEntrada,
    comAtual,
  ).map((c) => ({
    valor: c.id,
    rotulo:
      c.id === l.categoria?.id &&
      categorias.find((o) => o.id === c.id)?.arquivada
        ? `${c.nome} (arquivada)`
        : c.nome,
  }));
  // Importado sem categoria: nada vem marcado; a pessoa escolhe (D15).
  const escolher = exigeEscolhaDeCategoria(l);
  const categoria = opcoesDeCategoria.some((o) => o.valor === categoriaId)
    ? categoriaId
    : escolher
      ? ""
      : (opcoesDeCategoria[0]?.valor ?? "");
  const opcoesNaTela = escolher
    ? [{ valor: "", rotulo: "Escolha a categoria" }, ...opcoesDeCategoria]
    : opcoesDeCategoria;

  function falhar(e: unknown) {
    if (e instanceof ErroDeApi && e.status === 401)
      void consultas.invalidateQueries({ queryKey: ["eu"] });
    setErro(
      e instanceof ErroDeApi
        ? e.message
        : "Não foi possível concluir. Tente de novo.",
    );
    setTentativa((t) => t + 1);
  }

  async function concluir(acao: () => Promise<unknown>) {
    setErro(undefined);
    setEnviando(true);
    try {
      await acao();
      await Promise.all([
        consultas.invalidateQueries({ queryKey: ["lancamentos"] }),
        consultas.invalidateQueries({ queryKey: ["saldos"] }),
        consultas.invalidateQueries({ queryKey: ["visao-geral"] }),
      ]);
      aoFechar();
    } catch (e) {
      falhar(e);
      setEnviando(false);
    }
  }

  function salvar(e: FormEvent) {
    e.preventDefault();
    const centavos = centavosDeTexto(valor);
    if (!centavos)
      return falhar(
        new ErroDeApi(400, "Informe um valor maior que zero, como 142,50."),
      );
    if (!descricao.trim())
      return falhar(new ErroDeApi(400, "Informe a descrição."));
    if (!transferencia && !categoria)
      return falhar(new ErroDeApi(400, "Escolha a categoria."));
    const corpo = transferencia
      ? {
          natureza: "TRANSFERENCIA",
          valorCentavos: centavos,
          data,
          descricao: descricao.trim(),
        }
      : {
          natureza,
          valorCentavos: centavos,
          data,
          descricao: descricao.trim(),
          contraparte: contraparte.trim() || null,
          categoriaId: categoria || null,
        };
    void concluir(() => editarLancamento(l.id, escopo, corpo));
  }

  return (
    <dialog
      ref={ref}
      className="dialogo"
      aria-labelledby="titulo-editar"
      onCancel={aoFechar}
    >
      <h2 id="titulo-editar" className="dialogo-titulo">
        {transferencia ? "Editar transferência" : "Editar lançamento"}
      </h2>
      {transferencia && !doBanco && (
        <p className="cartao-nota">
          A mudança vale para as duas contas da transferência.
        </p>
      )}
      {doBanco && (
        <p className="cartao-nota">
          {l.origem === "MANUAL"
            ? "Esta conta agora vem do banco. Lançado à mão antes de ligar"
            : "Veio do banco"}
          :{" "}
          <span className="num">
            {formatarReais(Math.abs(n(l.valorCentavos)))}
          </span>{" "}
          em {l.data.slice(8, 10)}/{l.data.slice(5, 7)}
          {l.confirmacao === "A_CONFIRMAR"
            ? ", ainda a confirmar no banco"
            : ""}
          . {oQueSeMudaNoImportado(transferencia)}
          {fimDaNotaDoImportado(l)}
          .{transferencia ? " A mudança vale para as duas contas da transferência." : ""}
          {apagavel
            ? " Se ele repete um lançamento que veio do banco, apague."
            : ""}
        </p>
      )}
      <Alerta mensagem={erro} tentativa={tentativa} />
      <form className="bloco-form" onSubmit={salvar} noValidate>
        {!transferencia && !parcelado && !doBanco && (
          <CampoSelecao
            rotulo="Tipo"
            valor={tipo}
            aoMudar={setTipo}
            opcoes={[
              { valor: "DESPESA", rotulo: "Despesa" },
              { valor: "RECEITA", rotulo: "Receita" },
              { valor: "ESTORNO", rotulo: "Estorno" },
            ]}
          />
        )}
        {!doBanco && (
          <Campo
            rotulo={parcelado ? "Valor da parcela" : "Valor"}
            valor={valor}
            aoMudar={setValor}
            inputMode="decimal"
            classeEntrada="num"
            autoComplete="off"
          />
        )}
        <Campo
          rotulo="Descrição"
          valor={descricao}
          aoMudar={setDescricao}
          maxLength={140}
          autoComplete="off"
        />
        {!transferencia && (
          <>
            {!doBanco && (
              <Campo
                rotulo="Contraparte (opcional)"
                valor={contraparte}
                aoMudar={setContraparte}
                maxLength={140}
                autoComplete="off"
              />
            )}
            <CampoSelecao
              rotulo="Categoria"
              valor={categoria}
              aoMudar={setCategoriaId}
              opcoes={opcoesNaTela}
            />
          </>
        )}
        {!doBanco && (
          <Campo rotulo="Data" tipo="date" valor={data} aoMudar={setData} />
        )}
        {parcelado && (
          <fieldset className="escolha">
            <legend className="campo-rotulo">
              Parcela {l.parcela}/{l.parcelas}: aplicar a
            </legend>
            <label className="campo-check">
              <input
                type="radio"
                name="escopo"
                checked={escopo === "este"}
                onChange={() => setEscopo("este")}
              />
              Só esta parcela
            </label>
            <label className="campo-check">
              <input
                type="radio"
                name="escopo"
                checked={escopo === "proximos"}
                onChange={() => setEscopo("proximos")}
              />
              Esta e as próximas
            </label>
          </fieldset>
        )}
        {!confirmandoApagar && (
          <div className="acoes-linha">
            <button
              type="submit"
              className="botao-primario"
              disabled={enviando}
            >
              {enviando ? "Salvando…" : "Salvar"}
            </button>
            <button
              type="button"
              className="botao-secundario"
              onClick={aoFechar}
            >
              Cancelar
            </button>
            {apagavel && (
              <button
                type="button"
                className="botao-perigo"
                disabled={enviando}
                onClick={() => setConfirmandoApagar(true)}
              >
                Apagar
              </button>
            )}
          </div>
        )}
      </form>
      {confirmandoApagar && (
        <div
          className="confirmacao"
          role="group"
          aria-labelledby="titulo-apagar"
        >
          <p id="titulo-apagar" className="confirmacao-texto">
            {transferencia
              ? "Apagar a transferência nas duas contas?"
              : parcelado && escopo === "proximos"
                ? "Apagar esta parcela e as próximas?"
                : "Apagar este lançamento?"}
          </p>
          <div className="acoes-linha">
            <button
              type="button"
              className="botao-perigo"
              disabled={enviando}
              onClick={() =>
                void concluir(() => apagarLancamento(l.id, escopo))
              }
            >
              {enviando ? "Apagando…" : "Apagar"}
            </button>
            <button
              type="button"
              className="botao-secundario"
              disabled={enviando}
              onClick={() => setConfirmandoApagar(false)}
            >
              Voltar
            </button>
          </div>
        </div>
      )}
    </dialog>
  );
}
