import { Navigate, NavLink, Outlet, useNavigate } from "react-router";
import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { useEstadoDoCadastro } from "../api/cadastro";
import { sair, useEu } from "../api/autenticacao";
import { Pessoa } from "../componentes/Pessoa";
import { SeletorDeTema } from "../componentes/SeletorDeTema";

const icone = (filhos: ReactNode) => (
  <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true">
    {filhos}
  </svg>
);

const itens = [
  {
    para: "/",
    rotulo: "Visão geral",
    icone: icone(
      <>
        <rect x="3" y="3" width="7" height="7" rx="1.5" />
        <rect x="14" y="3" width="7" height="7" rx="1.5" />
        <rect x="3" y="14" width="7" height="7" rx="1.5" />
        <rect x="14" y="14" width="7" height="7" rx="1.5" />
      </>,
    ),
  },
  { para: "/lancamentos", rotulo: "Lançamentos", icone: icone(<path d="M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01" />) },
  { para: "/lancamentos/revisar", rotulo: "A conferir", icone: icone(<path d="M20 6 9 17l-5-5" />) },
  {
    para: "/orcamento",
    rotulo: "Orçamento",
    icone: icone(
      <>
        <path d="M21 12A9 9 0 1 1 12 3v9z" />
        <path d="M15 3.5A9 9 0 0 1 20.5 9H15z" />
      </>,
    ),
  },
  {
    para: "/boletos",
    rotulo: "Boletos e faturas",
    icone: icone(
      <>
        <rect x="3" y="5" width="18" height="16" rx="2" />
        <path d="M3 10h18M8 3v4M16 3v4" />
      </>,
    ),
  },
  {
    para: "/metas",
    rotulo: "Metas e investimentos",
    icone: icone(
      <>
        <circle cx="12" cy="12" r="9" />
        <circle cx="12" cy="12" r="5" />
        <circle cx="12" cy="12" r="1" />
      </>,
    ),
  },
  { para: "/assistente", rotulo: "Assistente", icone: icone(<path d="M12 3l1.8 5.2L19 10l-5.2 1.8L12 17l-1.8-5.2L5 10l5.2-1.8z" />) },
];

const itensSistema = [
  {
    para: "/contas",
    rotulo: "Contas e cartões",
    icone: icone(
      <>
        <rect x="2" y="5" width="20" height="14" rx="2" />
        <path d="M2 10h20M6 15h4" />
      </>,
    ),
  },
  {
    para: "/conexoes",
    rotulo: "Conexões",
    icone: icone(
      <>
        <path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7" />
        <path d="M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7" />
      </>,
    ),
  },
  {
    para: "/dispositivos",
    rotulo: "Dispositivos",
    icone: icone(
      <>
        <rect x="7" y="2" width="10" height="20" rx="2" />
        <path d="M11 18h2" />
      </>,
    ),
  },
];

export function Layout() {
  const cadastro = useEstadoDoCadastro();
  // O cadastro vem primeiro: só depois dele a sessão é consultada.
  const eu = useEu(cadastro.isSuccess && !cadastro.data.disponivel);
  const navegar = useNavigate();
  const consultas = useQueryClient();
  const [saindo, setSaindo] = useState(false);
  const [erroAoSair, setErroAoSair] = useState(false);
  // Celular: "Mais" abre a navegação completa por cima da tela.
  const [menuAberto, setMenuAberto] = useState(false);
  const fecharMenu = () => setMenuAberto(false);

  async function aoSair() {
    setSaindo(true);
    setErroAoSair(false);
    try {
      await sair();
    } catch {
      // Não finge que saiu: a sessão pode seguir válida.
      setErroAoSair(true);
      setSaindo(false);
      return;
    }
    consultas.clear();
    void navegar("/entrar", { replace: true });
  }

  if (cadastro.isPending) return null;
  if (cadastro.isError)
    return (
      <div className="pagina-centro">
        <p role="alert" className="alerta-form">
          Não foi possível consultar o cadastro.
        </p>
        <div>
          <button type="button" className="botao-secundario" onClick={() => void cadastro.refetch()}>
            Tentar de novo
          </button>
        </div>
      </div>
    );
  if (cadastro.data?.disponivel) return <Navigate to="/cadastro" replace />;
  // Rotas públicas não passam por aqui, então não há laço: 401 leva a /entrar uma vez.
  if (eu.isPending) return null;
  if (eu.error?.status === 401) return <Navigate to="/entrar" replace />;
  if (eu.isError)
    return (
      <div className="pagina-centro">
        <p role="alert" className="alerta-form">
          {eu.error.message}
        </p>
      </div>
    );

  return (
    <div className={`casca${menuAberto ? " menu-aberto" : ""}`}>
      <aside className="lateral" id="navegacao-completa">
        <div className="marca">
          <div className="marca-nome">Gestor Financeiro</div>
          <div className="subtitulo">
            {eu.data.apelido}
            {eu.data.apelidoDoConjuge ? ` e ${eu.data.apelidoDoConjuge}` : ""}
          </div>
        </div>
        <nav className="nav" aria-label="Principal">
          {itens.map((item) => (
            <NavLink key={item.para} to={item.para} end={item.para === "/" || item.para === "/lancamentos"} onClick={fecharMenu}>
              {item.icone}
              {item.rotulo}
            </NavLink>
          ))}
        </nav>
        <nav className="nav" aria-label="Sistema">
          <span className="nav-secao">Configurar</span>
          {itensSistema.map((item) => (
            <NavLink key={item.para} to={item.para} onClick={fecharMenu}>
              {item.icone}
              {item.rotulo}
            </NavLink>
          ))}
        </nav>
        <div className="lateral-rodape">
          <SeletorDeTema />
          {erroAoSair && (
            <p role="alert" className="alerta-form">
              Não foi possível sair. Tente de novo.
            </p>
          )}
          <div className="casal">
            <Pessoa quem={eu.data.apelido} />
            {eu.data.apelidoDoConjuge && <Pessoa quem={eu.data.apelidoDoConjuge} />}
            <span>{eu.data.apelido} entrou</span>
          </div>
          <button type="button" className="botao-secundario" onClick={() => void aoSair()} disabled={saindo}>
            Sair
          </button>
        </div>
      </aside>
      <main className="conteudo">
        <Outlet />
      </main>
      <nav className="barra-inferior" aria-label="Atalhos">
        <NavLink to="/" end onClick={fecharMenu}>
          <span aria-hidden="true">◐</span>Início
        </NavLink>
        <NavLink to="/lancamentos" end onClick={fecharMenu}>
          <span aria-hidden="true">≡</span>Lançamentos
        </NavLink>
        <NavLink to="/lancamentos/revisar" onClick={fecharMenu}>
          <span aria-hidden="true">✓</span>Conferir
        </NavLink>
        <button type="button" aria-expanded={menuAberto} aria-controls="navegacao-completa" onClick={() => setMenuAberto((a) => !a)}>
          <span aria-hidden="true">⋯</span>Mais
        </button>
      </nav>
    </div>
  );
}
