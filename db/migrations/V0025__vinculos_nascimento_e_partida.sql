-- V0025 — Fase 2, etapa 6 (Tarefa 6.3, PR E6b da D24): de onde vem cada aplicação do grupo e o ponto de partida da E6.
--
-- no_nascimento: só de aplicação. Verdadeiro quando ela estava no grupo quando ele nasceu: só ela, se nasceu pendente ou
--   sem valor, ajusta o saldo inicial com o primeiro valor (D21). Falso: entrou depois; o valor dela é aporte e vai para
--   "A conferir" como aplicação nova (D24, Q1). As de hoje ficam verdadeiras (não dá para saber; o ponto de partida as cobre).
-- partida_em: o dia da primeira leitura do grupo na E6 (o ponto de partida, D24, Q3/Q4). Grupo nascido depois desta
--   migração parte do nascimento. Grupo de antes (nulo): na primeira leitura, a diferença acumulada vai uma vez para
--   "A conferir" ("Diferença até DD/MM") e nunca vira rendimento automático.

ALTER TABLE integracoes.vinculos
    ADD COLUMN no_nascimento boolean NOT NULL DEFAULT true,
    ADD COLUMN partida_em date NULL;

ALTER TABLE integracoes.vinculos ADD CONSTRAINT ck_vinculos_partida_so_de_aplicacao
    CHECK (partida_em IS NULL OR tipo = 'INVESTIMENTO');
