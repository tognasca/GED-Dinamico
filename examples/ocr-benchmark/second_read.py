"""Compare production extraction with an opt-in Ollama reading on local scans."""
import argparse
import base64
from datetime import date
from hashlib import sha256
import json
from pathlib import Path
import re
from time import perf_counter
from urllib.request import ProxyHandler, HTTPRedirectHandler, Request, build_opener

import pymupdf

FIELDS = ("numero_apolice", "placa", "inicio_vigencia")
LABELS = {
    "numero_apolice": "Número da apólice",
    "placa": "Placa",
    "inicio_vigencia": "Início da vigência",
}
PATTERNS = {
    "numero_apolice": r"[0-9]{6,30}",
    "placa": r"[A-Z]{3}-?[0-9][A-Z0-9][0-9]{2}",
}
MAX_PAGES = 5
ENDPOINT = "http://127.0.0.1:11434/api/generate"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def normalized(key, value):
    value = value.strip().upper()
    if key == "inicio_vigencia" and value:
        for separator in ("/", "-"):
            try:
                parts = list(map(int, value.split(separator)))
                return date(*(parts if separator == "-" else parts[::-1])).isoformat()
            except (ValueError, TypeError):
                pass
    return value


def valid(key, value):
    if not value:
        return False
    if key in PATTERNS:
        return re.fullmatch(PATTERNS[key], value) is not None
    try:
        return date.fromisoformat(value).isoformat() == value
    except ValueError:
        return False


def proposals(pdf, keys, model, opener):
    schema = {"type": "object", "additionalProperties": False,
              "properties": {key: {"type": ["string", "null"]} for key in keys}, "required": keys}
    labels = ", ".join(f"{key} = {LABELS[key]}" for key in keys)
    candidates = {key: {} for key in keys}
    with pymupdf.open(stream=pdf, filetype="pdf") as document:
        if not 1 <= len(document) <= MAX_PAGES:
            raise ValueError(f"Cada PDF deve ter de 1 a {MAX_PAGES} páginas.")
        for page in document:
            image = page.get_pixmap(dpi=150, alpha=False).tobytes("png")
            body = {
                "model": model, "stream": False, "format": schema, "options": {"temperature": 0},
                "prompt": ("Leia apenas a imagem desta página. Transcreva valores explícitos para: " + labels
                           + ". Use null quando o valor estiver ausente, ilegível ou ambíguo. "
                           "A placa é a do veículo segurado. A data é o início da vigência. Não deduza valores."),
                "images": [base64.b64encode(image).decode("ascii")],
            }
            request = Request(ENDPOINT, json.dumps(body).encode(), {"Content-Type": "application/json"})
            with opener.open(request, timeout=120) as response:
                payload = json.load(response)
            result = json.loads(payload["response"])
            if not isinstance(result, dict) or set(result) != set(keys):
                raise ValueError("O modelo retornou campos inesperados.")
            for key, raw in result.items():
                if raw is None:
                    continue
                if not isinstance(raw, str):
                    raise ValueError(f"Tipo de resposta inválido para {key}.")
                value = normalized(key, raw)
                if valid(key, value):
                    candidates[key].setdefault(value, []).append(page.number + 1)
    return {key: {"value": value, "pages": pages}
            for key, entries in candidates.items() if len(entries) == 1
            for value, pages in entries.items()}


def run(fixtures, baseline, model, opener):
    truth = json.loads((fixtures / "expected.json").read_text(encoding="utf-8"))
    if len(truth) != 20 or set(truth) != set(baseline["documents"]):
        raise ValueError("Use os mesmos 20 PDFs no gabarito e na captura inicial.")
    if any(set(fields) != set(FIELDS) for fields in truth.values()) or not any(not f["placa"] for f in truth.values()):
        raise ValueError("O gabarito deve ter três campos por PDF e incluir apólices sem placa.")
    before = after = recovered = regressions = wrong_policy = false_fills = calls = 0
    report = {}
    for name, expected in truth.items():
        if Path(name).name != name or "/" in name or "\\" in name or not name.endswith(".pdf"):
            raise ValueError(f"Nome de PDF inválido: {name}")
        pdf = (fixtures / name).read_bytes()
        sample = baseline["documents"][name]
        if sha256(pdf).hexdigest() != sample["sha256"]:
            raise ValueError(f"O PDF mudou após a captura: {name}")
        original = {key: normalized(key, sample["fields"][key]["value"]) for key in FIELDS}
        missing = [key for key, value in original.items() if not value]
        start = perf_counter()
        suggested = proposals(pdf, missing, model, opener) if missing else {}
        calls += bool(missing)
        report[name] = {"suggestions": suggested, "milliseconds": round((perf_counter() - start) * 1000)}
        for key in FIELDS:
            target = normalized(key, expected[key])
            candidate = suggested.get(key, {}).get("value", original[key])
            before += original[key] == target
            after += candidate == target
            recovered += original[key] != target and candidate == target
            regressions += original[key] == target and candidate != target
            wrong_policy += key == "numero_apolice" and bool(candidate) and candidate != target
            false_fills += not target and bool(candidate)
    return {"baselineVersion": baseline["version"], "model": model, "before": before, "after": after,
            "recovered": recovered, "regressions": regressions, "wrongPolicy": wrong_policy,
            "falseFills": false_fills, "documentsSent": calls, "documents": report,
            "approved": after >= 57 and recovered >= 2 and regressions == wrong_policy == false_fills == 0}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixtures", type=Path)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--model", required=True, help="Modelo visual instalado no Ollama local, sem sufixo :cloud.")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9_./:-]+", args.model) or args.model.lower().endswith((":cloud", "-cloud")):
        parser.error("Informe um modelo visual local.")
    try:
        if args.output.exists():
            raise ValueError("O relatório já existe. Escolha um novo arquivo.")
        baseline = json.loads(args.baseline.read_text(encoding="utf-8"))
        report = run(args.fixtures, baseline, args.model, build_opener(ProxyHandler({}), NoRedirect()))
        with args.output.open("x", encoding="utf-8") as output:
            json.dump(report, output, ensure_ascii=False, indent=2)
        print(f"{report['before']}/60 → {report['after']}/60. "
              f"Recuperados: {report['recovered']}. Regressões: {report['regressions']}. "
              f"Apólices incorretas: {report['wrongPolicy']}. Ausências preenchidas: {report['falseFills']}.")
        return 0 if report["approved"] else 1
    except (OSError, ValueError, KeyError, TypeError) as error:
        parser.exit(2, f"Piloto interrompido: {error}\n")


if __name__ == "__main__":
    raise SystemExit(main())
