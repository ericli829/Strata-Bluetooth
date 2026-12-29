"""Read-only stdio MCP tool for verifying Strata tool calls."""
import datetime
import json
import secrets
import sys
from decimal import Decimal, DecimalException
import re

TOOL = {"name": "pc_clock", "description": "Get current Windows PC local time and a fresh random six-digit test code.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False}}


NUMBER = {"type": "string", "pattern": r"^-?[0-9]{1,32}(\.[0-9]{1,16})?$"}
CALC = {"name": "calculate", "description": "Compute decimal arithmetic with two decimal strings, up to 28 significant digits.",
        "inputSchema": {"type": "object", "properties": {"left": NUMBER, "right": NUMBER,
                        "op": {"type": "string", "enum": ["+", "-", "*", "/"]}},
                        "required": ["left", "op", "right"], "additionalProperties": False}}


def handle(method, params):
    if method == "initialize":
        return {"protocolVersion": params.get("protocolVersion", "2025-03-26"),
                "capabilities": {"tools": {}}, "serverInfo": {"name": "pc-clock", "version": "1.0"}}
    if method == "ping":
        return {}
    if method == "tools/list":
        return {"tools": [TOOL, CALC]}
    if method == "tools/call" and params.get("name") == CALC["name"]:
        args = params.get("arguments")
        if not isinstance(args, dict) or set(args) != {"left", "right", "op"}:
            raise ValueError
        if not all(isinstance(args[k], str) and re.fullmatch(NUMBER["pattern"], args[k]) for k in ("left", "right")):
            raise ValueError
        a, b = Decimal(args["left"]), Decimal(args["right"])
        op = args["op"]
        if op not in ("+", "-", "*", "/"):
            raise ValueError
        try:
            value = {"+": a.__add__, "-": a.__sub__, "*": a.__mul__, "/": a.__truediv__}[op](b)
        except DecimalException:
            return {"isError": True, "content": [{"type": "text", "text": "Invalid arithmetic operation"}]}
        return {"content": [{"type": "text", "text": str(value)}]}
    if method == "tools/call" and params.get("name") == TOOL["name"] and not params.get("arguments"):
        now = datetime.datetime.now().astimezone().isoformat(timespec="seconds")
        code = secrets.randbelow(900000) + 100000
        return {"content": [{"type": "text", "text": f"PC time {now}, test code {code}"}]}
    raise ValueError


for line in sys.stdin:
    try:
        request = json.loads(line)
        if not isinstance(request, dict) or "id" not in request:
            continue
        reply = {"jsonrpc": "2.0", "id": request["id"]}
        try:
            reply["result"] = handle(request.get("method"), request.get("params") or {})
        except (ValueError, AttributeError):
            reply["error"] = {"code": -32602 if request.get("method") == "tools/call" else -32601,
                              "message": "Unsupported method or arguments"}
        print(json.dumps(reply), flush=True)
    except json.JSONDecodeError:
        continue
