-- V0024 — Fase 2, etapa 6 (Tarefa 6.3, PR E6b da D24): os itens de "A conferir" do rendimento do grupo de investimento.
--
-- Tipos novos:
--   DIFERENCA_NEGATIVA   o banco mostra menos que o sistema no grupo (decisão 4); recalculada a cada sincronização e
--                        fechada sozinha (RESOLVIDO_PELO_BANCO) quando a diferença volta a ser >= 0 (D24, Q2);
--   DIFERENCA_ACUMULADA  a diferença do grupo na primeira leitura da E6 ("Diferença até DD/MM"), uma vez só (D24, Q3/Q4);
--   APLICACAO_NOVA       aplicação que entrou no grupo depois do nascimento: é aporte, não saldo inicial (D24, Q1).
-- Resoluções novas: IR_IOF_TAXA, RESOLVIDO_PELO_BANCO, RENDIMENTO e AJUSTAR_SALDO_INICIAL.
-- saldo_inicial_alvo_centavos: só na DIFERENCA_ACUMULADA, o saldo inicial absoluto do grupo se o casal escolher "ajustar o
-- saldo inicial" (calculado na leitura, idempotente: pedir de novo dá o mesmo valor).

ALTER TABLE lancamentos.itens_a_conferir DROP CONSTRAINT ck_itens_a_conferir_tipo;
ALTER TABLE lancamentos.itens_a_conferir ADD CONSTRAINT ck_itens_a_conferir_tipo
    CHECK (tipo IN ('TRANSFERENCIA_SEM_PAR', 'PENDENTE_SUMIU', 'PENDENTE_SEM_PAR', 'APORTE_OU_RESGATE', 'DIFERENCA_NEGATIVA',
                    'DIFERENCA_ACUMULADA', 'APLICACAO_NOVA'));

ALTER TABLE lancamentos.itens_a_conferir DROP CONSTRAINT ck_itens_a_conferir_resolucao;
ALTER TABLE lancamentos.itens_a_conferir ADD CONSTRAINT ck_itens_a_conferir_resolucao
    CHECK (resolucao IN ('TRANSFERENCIA', 'GASTO', 'RECEITA', 'APORTE', 'RESGATE', 'CIENTE', 'PAREADO_AUTOMATICAMENTE', 'IR_IOF_TAXA',
                         'RESOLVIDO_PELO_BANCO', 'RENDIMENTO', 'AJUSTAR_SALDO_INICIAL'));

ALTER TABLE lancamentos.itens_a_conferir
    ADD COLUMN saldo_inicial_alvo_centavos bigint NULL
        CHECK (saldo_inicial_alvo_centavos BETWEEN -100000000000 AND 100000000000);

ALTER TABLE lancamentos.itens_a_conferir ADD CONSTRAINT ck_itens_a_conferir_alvo_so_da_acumulada
    CHECK (saldo_inicial_alvo_centavos IS NULL OR tipo = 'DIFERENCA_ACUMULADA');
