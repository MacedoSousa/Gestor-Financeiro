/** "2026-11" ± meses. */
export function somarMeses(mes: string, delta: number): string {
  const [ano, m] = mes.split("-").map(Number);
  const d = new Date(ano ?? 2000, (m ?? 1) - 1 + delta, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

export function nomeDoMes(mes: string): string {
  const [ano, m] = mes.split("-").map(Number);
  const texto = new Date(ano ?? 2000, (m ?? 1) - 1, 1).toLocaleDateString("pt-BR", { month: "long", year: "numeric" });
  return texto.charAt(0).toUpperCase() + texto.slice(1);
}

/** Só o nome do mês, sem o ano ("outubro"). */
export function soNomeDoMes(mes: string): string {
  const [ano, m] = mes.split("-").map(Number);
  return new Date(ano ?? 2000, (m ?? 1) - 1, 1).toLocaleDateString("pt-BR", { month: "long" });
}

const MESES_CURTOS = ["jan", "fev", "mar", "abr", "mai", "jun", "jul", "ago", "set", "out", "nov", "dez"];

/** "2029-03" → "mar/2029". */
export function mesCurto(aaaaMm: string): string {
  const [ano, m] = aaaaMm.split("-");
  return `${MESES_CURTOS[Number(m) - 1] ?? "?"}/${ano ?? ""}`;
}

/** "Hoje, 18 de novembro", "Ontem, 17 de novembro" ou "15 de novembro" (só datas AAAA-MM-DD, sem fuso). */
export function rotuloDoDia(data: string, hoje: string): string {
  const [a, m, d] = data.split("-").map(Number);
  const texto = new Date(a ?? 2000, (m ?? 1) - 1, d ?? 1).toLocaleDateString("pt-BR", { day: "numeric", month: "long" });
  if (data === hoje) return `Hoje, ${texto}`;
  const [ha, hm, hd] = hoje.split("-").map(Number);
  const ontem = new Date(ha ?? 2000, (hm ?? 1) - 1, (hd ?? 1) - 1);
  const ontemIso = `${ontem.getFullYear()}-${String(ontem.getMonth() + 1).padStart(2, "0")}-${String(ontem.getDate()).padStart(2, "0")}`;
  return data === ontemIso ? `Ontem, ${texto}` : texto;
}

/** Agrupa itens já ordenados pela data, mantendo a ordem (o extrato vem por data decrescente). */
export function agruparPorDia<T extends { data: string }>(itens: readonly T[]): { data: string; itens: T[] }[] {
  const grupos: { data: string; itens: T[] }[] = [];
  for (const item of itens) {
    const ultimo = grupos[grupos.length - 1];
    if (ultimo && ultimo.data === item.data) ultimo.itens.push(item);
    else grupos.push({ data: item.data, itens: [item] });
  }
  return grupos;
}
