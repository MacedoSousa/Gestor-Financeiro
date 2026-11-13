-- V0022 — Fase 2, etapa 6 (Tarefa 6.3, ordem D21 do CEO): o primeiro valor de uma aplicação que ficou fora do saldo
-- inicial do grupo ajusta o saldo inicial e nunca vira rendimento.
--
-- no_saldo_inicial: só de aplicação. Verdadeiro quando o valor dela já está no saldo inicial do grupo (nasceu ATIVA e com
-- valor, ou o saldo foi refeito pela D22 com ela ativa). Falso: nasceu sem valor, PENDENTE ou DESCONHECIDA; quando ela
-- aparecer ATIVA com valor, a sincronização soma o valor ao saldo inicial (pelo contrato do Contas, auditado) e marca.
-- Os vínculos de hoje: verdadeiro para a aplicação agrupada que a última leitura viu ATIVA e com valor.

ALTER TABLE integracoes.vinculos
    ADD COLUMN no_saldo_inicial boolean NOT NULL DEFAULT false;

ALTER TABLE integracoes.vinculos ADD CONSTRAINT ck_vinculos_no_saldo_inicial_so_de_aplicacao
    CHECK (NOT no_saldo_inicial OR tipo = 'INVESTIMENTO');

UPDATE integracoes.vinculos SET no_saldo_inicial = true
WHERE tipo = 'INVESTIMENTO' AND conta_id IS NOT NULL AND NOT is_deleted
  AND situacao_banco = 'ATIVA' AND valor_banco_centavos IS NOT NULL;
