"""Ponte Home Assistant (Alexa Media Player) -> PhoneBox.

Le os sensores de lembrete/alarme/timer que o Alexa Media Player cria para cada
Echo, monta uma lista unica ordenada por horario e publica no PhoneBox com
POST /api/push/<chave>. No painel, use um widget "Pushed value" (Valor enviado)
com a mesma chave e estilo "List".

Uso:  python alexa_lembretes.py --config   (cria/mostra o config.json)
      python alexa_lembretes.py --test     (testa a conexao com o HA e lista os sensores encontrados)
      python alexa_lembretes.py --once     (publica uma vez e sai)
      python alexa_lembretes.py            (publica a cada N segundos)

O token do Home Assistant fica so em config.json, nesta pasta, e nunca vai para o celular.
"""
import argparse
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
CONFIG_PATH = Path(os.environ.get("ALEXA_LEMBRETES_CONFIG", HERE / "config.json"))

# o console do Windows costuma ser cp1252 e os emojis/acentos da saida quebrariam nele
for _stream in (sys.stdout, sys.stderr):
    if hasattr(_stream, "reconfigure"):
        _stream.reconfigure(encoding="utf-8", errors="replace")

DEFAULT_CONFIG = {
    "homeAssistant": {
        "url": "http://192.168.31.229:8123",
        "token": "",
    },
    "phonebox": {
        # no mesmo PC do agente: http://127.0.0.1:8765 sem token.
        # de outra maquina (container no servidor): https://<ip-do-pc>:8766 com a webhook key.
        "url": "http://127.0.0.1:8765",
        "key": "alexa-lembretes",
        "token": "",
        # o agente usa um certificado proprio na porta 8766; deixe true para aceita-lo
        "insecureTls": False,
    },
    "title": "Lembretes Alexa",
    "icon": "\u23f0",
    "intervalSeconds": 60,
    "maxItems": 12,
    "showDevice": True,
    "kinds": {
        "reminder": True,
        "alarm": True,
        "timer": False,
    },
    "devices": [],
    "extraEntities": [],
}

# O Alexa Media Player nomeia as entidades no idioma do Home Assistant, entao cada
# tipo aceita o sufixo em ingles e em portugues.
KIND_SUFFIX = {
    "reminder": ("_next_reminder", "_proximo_lembrete"),
    "alarm": ("_next_alarm", "_proximo_alarme"),
    "timer": ("_next_timer", "_proximo_timer"),
}

# rotulos que o AMP acrescenta ao nome do Echo no friendly_name
DEVICE_TAILS = (
    " next reminder", " next alarm", " next timer",
    " proximo lembrete", " proximo alarme", " proximo timer",
    " próximo lembrete", " próximo alarme", " próximo timer",
)
KIND_LABEL = {
    "reminder": "Lembrete",
    "alarm": "Alarme",
    "timer": "Timer",
}
EMPTY_STATES = {"unavailable", "unknown", "none", "", "0"}


def log(msg):
    print(time.strftime("%H:%M:%S"), msg, flush=True)


ENV_PREFIX = "ALEXA_LEMBRETES_"


def env_overrides(cfg):
    """
    Deixa as variaveis de ambiente mandarem no arquivo, para a stack do Portainer
    guardar os segredos fora do Git. Ex.: ALEXA_LEMBRETES_HA_TOKEN.
    """
    def put(path, value, cast=str):
        if value is None or value == "":
            return
        try:
            value = cast(value)
        except (TypeError, ValueError):
            log(f"valor invalido em {ENV_PREFIX}{path}: {value!r}")
            return
        target = cfg
        for key in path[:-1]:
            target = target.setdefault(key, {})
        target[path[-1]] = value

    def flag(text):
        return str(text).strip().lower() in ("1", "true", "yes", "on", "sim")

    def listed(text):
        return [p.strip() for p in str(text).split(",") if p.strip()]

    env = os.environ.get
    put(["homeAssistant", "url"], env(ENV_PREFIX + "HA_URL"))
    put(["homeAssistant", "token"], env(ENV_PREFIX + "HA_TOKEN"))
    put(["phonebox", "url"], env(ENV_PREFIX + "PHONEBOX_URL"))
    put(["phonebox", "key"], env(ENV_PREFIX + "PHONEBOX_KEY"))
    put(["phonebox", "token"], env(ENV_PREFIX + "PHONEBOX_TOKEN"))
    put(["phonebox", "insecureTls"], env(ENV_PREFIX + "PHONEBOX_INSECURE_TLS"), flag)
    put(["title"], env(ENV_PREFIX + "TITLE"))
    put(["intervalSeconds"], env(ENV_PREFIX + "INTERVAL"), int)
    put(["maxItems"], env(ENV_PREFIX + "MAX_ITEMS"), int)
    put(["showDevice"], env(ENV_PREFIX + "SHOW_DEVICE"), flag)
    put(["devices"], env(ENV_PREFIX + "DEVICES"), listed)
    for kind in ("reminder", "alarm", "timer"):
        put(["kinds", kind], env(f"{ENV_PREFIX}{kind.upper()}S"), flag)
    return cfg


def load_config():
    if not CONFIG_PATH.exists():
        # com as variaveis de ambiente da stack o arquivo e dispensavel
        if os.environ.get(ENV_PREFIX + "HA_TOKEN"):
            return env_overrides(json.loads(json.dumps(DEFAULT_CONFIG)))
        try:
            CONFIG_PATH.parent.mkdir(parents=True, exist_ok=True)
            CONFIG_PATH.write_text(json.dumps(DEFAULT_CONFIG, indent=2, ensure_ascii=False), encoding="utf-8")
        except OSError as ex:
            log(f"nao consegui criar {CONFIG_PATH}: {ex}")
            return None
        log(f"config criado em {CONFIG_PATH} - preencha homeAssistant.token e rode de novo")
        return None
    # utf-8-sig: o Bloco de Notas e o PowerShell gravam um BOM que o utf-8 puro recusa
    try:
        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8-sig"))
    except ValueError as ex:
        log(f"{CONFIG_PATH} nao e um JSON valido: {ex}")
        return None
    if not isinstance(cfg, dict):
        log(f"{CONFIG_PATH} deveria conter um objeto JSON")
        return None
    merged = json.loads(json.dumps(DEFAULT_CONFIG))
    for key, value in cfg.items():
        if isinstance(value, dict) and isinstance(merged.get(key), dict):
            merged[key].update(value)
        else:
            merged[key] = value
    return env_overrides(merged)


def http_json(url, token=None, method="GET", payload=None, timeout=10, insecure=False):
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    if data is not None:
        req.add_header("Content-Type", "application/json")
    # o agente do PhoneBox usa um certificado proprio na porta da rede local
    context = None
    if insecure and url.lower().startswith("https://"):
        context = ssl.create_default_context()
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE
    with urllib.request.urlopen(req, timeout=timeout, context=context) as res:
        body = res.read().decode("utf-8")
        return json.loads(body) if body.strip() else None


def ha_states(cfg):
    ha = cfg["homeAssistant"]
    url = ha["url"].rstrip("/") + "/api/states"
    return http_json(url, token=ha["token"])


def wanted_suffixes(cfg):
    pairs = []
    for kind, on in cfg["kinds"].items():
        if on and kind in KIND_SUFFIX:
            pairs.extend((kind, suffix) for suffix in KIND_SUFFIX[kind])
    return pairs


def device_allowed(cfg, entity_id, device_name=""):
    """
    Filtra pelos Echos escolhidos em "devices". O nome que aparece no app da Alexa
    ("Echo Show 5") costuma ser o friendly_name, enquanto o entity_id pode ser bem
    diferente ("2o_echo_show_de_filipe"), entao os dois contam.
    """
    wanted = [str(n).strip().lower() for n in cfg.get("devices") or [] if str(n).strip()]
    if not wanted:
        return True
    alvo = entity_id.lower()
    nome = str(device_name or "").strip().lower()
    for name in wanted:
        if name in nome or name.replace(" ", "_") in alvo:
            return True
    return False


def pretty_device(entity_id, suffix, friendly):
    """Nome do Echo: prefere o friendly_name do HA, sem o rotulo do sensor."""
    if friendly:
        low = friendly.lower()
        for tail in DEVICE_TAILS:
            if low.endswith(tail):
                return friendly[: -len(tail)].strip()
    name = entity_id.split(".", 1)[-1]
    if suffix and name.endswith(suffix):
        name = name[: -len(suffix)]
    return name.replace("_", " ").strip().title()


def parse_when(state):
    """
    Converte em datetime o estado do sensor ou o alarmTime do atributo "brief".
    Aceita ISO 8601 e epoch; o Alexa Media Player usa milissegundos no alarmTime.
    """
    if state is None:
        return None
    text = str(state).strip()
    if not text:
        return None
    try:
        return datetime.fromisoformat(text.replace("Z", "+00:00"))
    except ValueError:
        pass
    try:
        number = float(text)
    except ValueError:
        return None
    if number <= 0:
        return None
    if number > 1e11:  # acima disso so faz sentido como milissegundos
        number /= 1000.0
    return datetime.fromtimestamp(number, tz=timezone.utc)


def fmt_when(when):
    local = when.astimezone()
    now = datetime.now(local.tzinfo)
    delta_days = (local.date() - now.date()).days
    clock = local.strftime("%H:%M")
    if delta_days == 0:
        return f"hoje {clock}"
    if delta_days == 1:
        return f"amanha {clock}"
    if 0 < delta_days < 7:
        return local.strftime("%a %H:%M").lower()
    return local.strftime("%d/%m %H:%M")


def brief_entries(attrs):
    """
    Os lembretes/alarmes ativos que o Alexa Media Player poe no atributo "brief",
    cada um com o seu rotulo ("Bater o ponto") e horario. O estado do sensor traz
    so o proximo, entao e daqui que sai a lista completa.
    """
    brief = attrs.get("brief")
    if not isinstance(brief, dict):
        return []
    active = brief.get("active")
    if not isinstance(active, list):
        return []
    out = []
    for raw in active:
        if not isinstance(raw, dict):
            continue
        if str(raw.get("status") or "ON").upper() != "ON":
            continue
        when = parse_when(raw.get("alarmTime"))
        if when is None:
            continue
        out.append({"text": str(raw.get("label") or "").strip(), "when": when})
    return out


def collect(cfg, states):
    suffixes = wanted_suffixes(cfg)
    extra = {str(e).strip() for e in cfg.get("extraEntities") or [] if str(e).strip()}
    found = []
    for entity in states:
        entity_id = entity.get("entity_id") or ""
        attrs = entity.get("attributes") or {}
        kind, suffix = None, ""
        for candidate_kind, candidate_suffix in suffixes:
            if entity_id.endswith(candidate_suffix):
                kind, suffix = candidate_kind, candidate_suffix
                break
        if kind is None and entity_id in extra:
            kind = "reminder"
        if kind is None:
            continue
        device = pretty_device(entity_id, suffix, attrs.get("friendly_name"))
        if not device_allowed(cfg, entity_id, device):
            continue

        entries = brief_entries(attrs)
        if not entries:
            # sem o detalhamento do "brief", usa o proximo horario do proprio estado
            state = str(entity.get("state") or "")
            if state.strip().lower() in EMPTY_STATES:
                continue
            when = parse_when(state)
            if when is None:
                continue
            entries = [{
                "text": attrs.get("summary") or attrs.get("reminder") or attrs.get("label") or "",
                "when": when,
            }]

        for entry in entries:
            found.append({
                "kind": kind,
                "device": device,
                "text": entry["text"],
                "when": entry["when"],
            })

    # o mesmo lembrete pode aparecer em mais de um Echo da conta
    unique, seen = [], set()
    for item in sorted(found, key=lambda i: i["when"]):
        mark = (item["kind"], item["text"].lower(), int(item["when"].timestamp()))
        if mark in seen:
            continue
        seen.add(mark)
        unique.append(item)
    return unique


def build_payload(cfg, items):
    max_items = max(1, int(cfg.get("maxItems") or 12))
    rows = []
    for item in items[:max_items]:
        label = item["text"] or KIND_LABEL.get(item["kind"], "Lembrete")
        if cfg.get("showDevice") and item["device"]:
            label = f"{label} \u00b7 {item['device']}"
        rows.append({"label": label, "value": fmt_when(item["when"])})
    payload = {
        "title": cfg.get("title") or "Lembretes Alexa",
        "icon": cfg.get("icon") or "",
        "items": rows,
    }
    if not rows:
        payload["items"] = [{"label": "Nenhum lembrete ativo", "value": ""}]
    return payload


def publish(cfg, payload):
    pb = cfg["phonebox"]
    url = pb["url"].rstrip("/") + "/api/push/" + pb["key"]
    http_json(url, token=pb.get("token") or None, method="POST", payload=payload,
              insecure=bool(pb.get("insecureTls")))


def cycle(cfg):
    states = ha_states(cfg)
    items = collect(cfg, states)
    payload = build_payload(cfg, items)
    publish(cfg, payload)
    return items


def run_test(cfg):
    states = ha_states(cfg)
    log(f"Home Assistant respondeu com {len(states)} entidades")
    suffixes = [s for _, s in wanted_suffixes(cfg)]
    hits = [e["entity_id"] for e in states if any(e["entity_id"].endswith(s) for s in suffixes)]
    if hits:
        log(f"sensores de lembrete/alarme encontrados ({len(hits)}):")
        for entity_id in sorted(hits):
            state = next(e.get("state") for e in states if e["entity_id"] == entity_id)
            log(f"   {entity_id} = {state}")
    else:
        log("nenhum sensor de lembrete/alarme encontrado (nem em ingles nem em portugues)")
        echoes = sorted({e["entity_id"] for e in states if e["entity_id"].startswith("media_player.")})
        if echoes:
            log("media_players visiveis (o Alexa Media Player cria um por Echo):")
            for entity_id in echoes[:25]:
                log(f"   {entity_id}")
        log("instale o Alexa Media Player pelo HACS se a lista acima nao tiver seus Echos")
    items = collect(cfg, states)
    log(f"itens que iriam para o PhoneBox: {len(items)}")
    print(json.dumps(build_payload(cfg, items), indent=2, ensure_ascii=False))


def main():
    parser = argparse.ArgumentParser(description="Ponte Alexa (via Home Assistant) -> PhoneBox")
    parser.add_argument("--config", action="store_true", help="cria/mostra o arquivo de configuracao")
    parser.add_argument("--test", action="store_true", help="testa a conexao e lista os sensores")
    parser.add_argument("--once", action="store_true", help="publica uma vez e sai")
    args = parser.parse_args()

    cfg = load_config()
    if cfg is None:
        return 1
    if args.config:
        shown = json.loads(json.dumps(cfg))
        if shown["homeAssistant"].get("token"):
            shown["homeAssistant"]["token"] = "(definido)"
        if shown["phonebox"].get("token"):
            shown["phonebox"]["token"] = "(definido)"
        log(f"config: {CONFIG_PATH}")
        print(json.dumps(shown, indent=2, ensure_ascii=False))
        return 0
    if not cfg["homeAssistant"].get("token"):
        log(f"falta homeAssistant.token em {CONFIG_PATH}")
        return 1

    try:
        if args.test:
            run_test(cfg)
            return 0
        if args.once:
            items = cycle(cfg)
            log(f"publicado: {len(items)} item(ns) em /api/push/{cfg['phonebox']['key']}")
            return 0
    except urllib.error.HTTPError as ex:
        log(f"erro HTTP {ex.code}: {ex.reason}")
        return 1
    except (urllib.error.URLError, OSError) as ex:
        log(f"erro de conexao: {ex}")
        return 1

    interval = max(15, int(cfg.get("intervalSeconds") or 60))
    log(f"publicando em /api/push/{cfg['phonebox']['key']} a cada {interval}s")
    while True:
        try:
            items = cycle(cfg)
            log(f"ok - {len(items)} item(ns)")
        except urllib.error.HTTPError as ex:
            log(f"erro HTTP {ex.code}: {ex.reason}")
        except (urllib.error.URLError, OSError) as ex:
            log(f"erro de conexao: {ex}")
        time.sleep(interval)


if __name__ == "__main__":
    sys.exit(main() or 0)
