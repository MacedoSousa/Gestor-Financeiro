import { describe, expect, it } from "vitest";
import { agruparPorDia, rotuloDoDia } from "./mes";

describe("rotuloDoDia", () => {
  it("hoje, ontem e outro dia", () => {
    expect(rotuloDoDia("2026-11-18", "2026-11-18")).toBe("Hoje, 18 de novembro");
    expect(rotuloDoDia("2026-11-17", "2026-11-18")).toBe("Ontem, 17 de novembro");
    expect(rotuloDoDia("2026-10-31", "2026-11-01")).toBe("Ontem, 31 de outubro");
    expect(rotuloDoDia("2026-11-15", "2026-11-18")).toBe("15 de novembro");
  });
});

describe("agruparPorDia", () => {
  it("junta dias seguidos e mantém a ordem", () => {
    const g = agruparPorDia([{ data: "b", id: 1 }, { data: "b", id: 2 }, { data: "a", id: 3 }]);
    expect(g.map((x) => [x.data, x.itens.map((i) => i.id)])).toEqual([["b", [1, 2]], ["a", [3]]]);
  });
});
