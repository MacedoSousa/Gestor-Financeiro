-- V0023 — Fase 2, etapa 6 (revisão da E6, achado 1): o ajuste da D21 não pode somar duas vezes.
--
-- O Contas grava o saldo inicial do grupo na conexão dele e confirma sozinho; a marca no_saldo_inicial é gravada depois,
-- pelo Integracoes. Se a sincronização caísse entre as duas, a próxima somaria o valor de novo. Agora a sincronização
-- grava primeiro, e confirma, o alvo absoluto do saldo inicial nas aplicações que entram (saldo_inicial_alvo_centavos);
-- só depois pede ao Contas esse valor (absoluto, idempotente) e, na mesma transação da marca, limpa o alvo. Caiu no
-- meio: a próxima sincronização pede o mesmo alvo de novo, sem somar.

ALTER TABLE integracoes.vinculos
    ADD COLUMN saldo_inicial_alvo_centavos bigint NULL
        CHECK (saldo_inicial_alvo_centavos BETWEEN -100000000000 AND 100000000000);

ALTER TABLE integracoes.vinculos ADD CONSTRAINT ck_vinculos_alvo_so_de_aplicacao_fora_do_saldo
    CHECK (saldo_inicial_alvo_centavos IS NULL OR (tipo = 'INVESTIMENTO' AND NOT no_saldo_inicial));
