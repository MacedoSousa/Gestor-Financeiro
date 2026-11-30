import { useId, useState } from "react";
import { aplicarTema, armazemDoNavegador, ehTema, lerTema, salvarTema, TEMAS, type Tema } from "../lib/tema";

/** Escolha do tema, salva só neste aparelho. "Automático" segue o claro/escuro do sistema. */
export function SeletorDeTema() {
  const id = useId();
  const [tema, setTema] = useState<Tema | null>(() => lerTema(armazemDoNavegador()));

  function escolher(valor: string) {
    const novo = ehTema(valor) ? valor : null;
    setTema(novo);
    salvarTema(novo, armazemDoNavegador());
    aplicarTema(novo, document.documentElement);
  }

  return (
    <div className="seletor-tema">
      <label htmlFor={id}>Tema</label>
      <select id={id} className="entrada" value={tema ?? ""} onChange={(e) => escolher(e.target.value)}>
        <option value="">Automático (segue o aparelho)</option>
        {TEMAS.map((t) => (
          <option key={t.id} value={t.id}>
            {t.rotulo}
          </option>
        ))}
      </select>
    </div>
  );
}
