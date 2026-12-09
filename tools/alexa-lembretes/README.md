# Lembretes da Alexa no PhoneBox

Ponte que lê os lembretes e alarmes dos dispositivos Echo no Home Assistant
(integração [Alexa Media Player](https://github.com/alandtse/alexa_media_player))
e os publica no PhoneBox como um widget **Pushed value** em modo lista.

O PhoneBox não tem widget nativo de Alexa: a Amazon não oferece API pública de
lembretes. Esta ponte cobre essa lacuna sem alterar o agente.

## Como funciona

```
Echo (lembrete) → Amazon → Alexa Media Player → Home Assistant
                                                      ↓ REST /api/states
                                               alexa_lembretes.py
                                                      ↓ POST /api/push/<chave>
                                            PhoneBox → widget "Pushed value"
```

O script lê os sensores `*_next_reminder` / `*_next_alarm` (ou, num Home Assistant
em português, `*_proximo_lembrete` / `*_proximo_alarme`). O estado do sensor traz
apenas o próximo horário, então a lista completa sai do atributo `brief.active`,
que guarda o rótulo de cada lembrete ("Bater o ponto") e o `alarmTime` em
milissegundos. Itens com `status` diferente de `ON` são ignorados, e um mesmo
lembrete que aparece em vários Echos da conta entra uma única vez.

## Configuração

Copie `config.exemplo.json` para `config.json` e preencha:

| Campo | Para que serve |
|---|---|
| `homeAssistant.url` | Endereço do Home Assistant |
| `homeAssistant.token` | Token de longa duração (perfil → Segurança) |
| `phonebox.url` | `http://127.0.0.1:8765` no mesmo PC do agente; `https://<ip-do-pc>:8766` de fora |
| `phonebox.key` | Chave do widget; precisa bater com a do painel |
| `phonebox.token` | Webhook key do PhoneBox — obrigatória quando não é `127.0.0.1` |
| `phonebox.insecureTls` | `true` na porta 8766: o agente usa certificado próprio |
| `devices` | Limita a alguns Echos, ex.: `["Echo Show 5"]`. Vazio = todos |
| `kinds` | Liga/desliga `reminder`, `alarm` e `timer` |
| `showDevice` | Mostra de qual Echo veio cada item |
| `intervalSeconds` | Intervalo entre publicações (mínimo 15) |

`config.json` fica fora do Git: ele guarda o token do Home Assistant e a webhook key.

## Uso

```sh
python alexa_lembretes.py --config   # cria/mostra a configuração (tokens mascarados)
python alexa_lembretes.py --test     # testa o HA e lista os sensores encontrados
python alexa_lembretes.py --once     # publica uma vez
python alexa_lembretes.py            # publica em laço
```

Comece sempre pelo `--test`: ele mostra quais sensores foram encontrados e o JSON
exato que iria para o painel. Se não achar nenhum sensor, ele lista os
`media_player.*` para você conferir se o Alexa Media Player reconheceu os Echos.

No Windows, `iniciar-alexa-lembretes.bat` sobe a ponte sem janela.

## No servidor (Docker)

O container não enxerga o `127.0.0.1` do seu PC, então aponte `phonebox.url` para
o endereço de rede do agente (`https://<ip-do-pc>:8766`) com a webhook key e
`insecureTls: true`.

```sh
mkdir -p config && cp config.exemplo.json config/config.json   # edite os tokens
docker compose up -d --build
docker compose logs -f
```

O `config/` é montado como somente-leitura e está no `.gitignore`.

## O widget

No PhoneBox: **Settings → página → adicionar widget → Pushed value**, com
`key` igual à de `phonebox.key` (padrão `alexa-lembretes`) e estilo **List**.

## Limitações

- O Alexa Media Player usa login não oficial da Amazon e pede reautenticação com
  2FA de tempos em tempos; quando isso acontece os sensores ficam `unavailable`
  e a lista aparece vazia até o novo login.
- Lembretes criados fora de um Echo (só no app) podem demorar a aparecer, no
  ritmo em que o Alexa Media Player atualiza seus sensores.
- Timers vêm desligados por padrão: são muito voláteis para um painel.
