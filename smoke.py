"""Run a small live smoke test against a running local GigaBridge."""
import argparse
import getpass
import http.client
import json
import sys
import urllib.parse
import urllib.request
import urllib.error

from upstream_audit.stream_shape import usage_shape

def send(base, body):
    req=urllib.request.Request(base+"/responses",json.dumps(body).encode(),
                               {"Content-Type":"application/json"})
    with urllib.request.urlopen(req,timeout=75) as response:
        for line in response:
            if line.startswith(b"data: {"):
                yield json.loads(line[6:])

def check(events, expected, show_usage=False):
    done=False; txt=[]; calls=[]
    for e in events:
        kind=e.get("type")
        if kind=="response.output_text.delta":txt.append(e.get("delta",""))
        if kind=="response.output_item.done" and e.get("item",{}).get("type","").endswith("_call"):
            calls.append(e["item"])
        if kind in ("response.failed", "response.incomplete", "error"):
            raise RuntimeError("SSE failed or incomplete")
        if kind=="response.completed":
            response = e.get("response", {})
            if done or response.get("status", "completed") != "completed":
                raise RuntimeError("Invalid SSE completion")
            done=True
            if show_usage:
                print("usage", json.dumps(usage_shape(response.get("usage"))))
    if not done:raise RuntimeError("SSE did not complete")
    if expected is not None and "".join(txt).strip()!=expected:
        raise RuntimeError("Unexpected text result")
    return calls

def single_call(calls, kind):
    if len(calls) != 1 or calls[0].get("type") != kind:
        raise RuntimeError(f"Expected one {kind}")
    call = calls[0]
    cid = call.get("call_id")
    if not isinstance(cid, str) or not cid.strip() or call.get("status", "completed") != "completed":
        raise RuntimeError(f"Invalid {kind} ID or status")
    return {k: call[k] for k in ("type", "call_id", "status", "arguments", "execution",
                                  "namespace", "name") if k in call}

def search_roundtrip(base):
    def parameters(key):
        return {"type": "object", "properties": {key: {"type": "string"}},
                "required": [key], "additionalProperties": False}

    search = {"type": "tool_search", "execution": "client", "parameters": parameters("query"),
              "description": "Find tools. Look up get_value with query get_value."}
    tool = {"type": "function", "name": "get_value", "description": "Read a synthetic number.",
            "defer_loading": True, "parameters": parameters("key")}
    namespace = {"type": "namespace", "name": "mcp__mock", "description": "Local mock.", "tools": [tool]}
    items = [{"role": "user", "content": "Найди инструмент get_value через tool_search (query=get_value), "
              "вызови get_value с key=fixture и верни только число из его результата."}]

    def step(choice, expected=None):
        body = {"model": "giga4-708b", "input": list(items), "tools": [search], "stream": True,
                "tool_choice": choice, "store": False, "max_output_tokens": 480}
        return check(send(base, body), expected, show_usage=True)

    lookup = single_call(step("required"), "tool_search_call")
    if lookup.get("execution") != "client" or lookup.get("arguments") != {"query": "get_value"}:
        raise RuntimeError("Unexpected search execution or query")
    items.extend([lookup, {"type": "tool_search_output", "execution": "client", "status": "completed",
                          "call_id": lookup["call_id"], "tools": [namespace]}])
    call = single_call(step("auto"), "function_call")
    if (call["call_id"] == lookup["call_id"] or call.get("namespace") != namespace["name"]
            or call.get("name") != tool["name"] or not isinstance(call.get("arguments"), str)
            or json.loads(call["arguments"]) != {"key": "fixture"}):
        raise RuntimeError("Unexpected namespaced function call")
    items.extend([call, {"type": "function_call_output", "call_id": call["call_id"], "output": "42"}])
    if step("auto", "42"):
        raise RuntimeError("Unexpected additional call")
    print("PASS: tool search, namespace and tool result 42")

def main(argv=None, *, base=None):
    parser=argparse.ArgumentParser()
    parser.add_argument("--tools",action="store_true",help="also verify a tool and its result round-trip")
    parser.add_argument("--search",action="store_true",help="verify client tool search and a namespaced function in three requests")
    args=parser.parse_args(argv)
    if base is None:
        read_url = getpass.getpass if sys.stdin.isatty() else input
        base=read_url("Local gateway URL: ").strip().rstrip("/")
    try:
        p=urllib.parse.urlsplit(base)
    except ValueError:
        raise SystemExit("Invalid local gateway URL") from None
    if p.scheme!="http" or p.hostname!="127.0.0.1" or p.username or p.password or p.query or p.fragment:
        raise SystemExit("Use a local GigaBridge URL on 127.0.0.1")
    schema={"type":"function","name":"get_value","description":"Returns the value of a synthetic fixture.",
            "parameters":{"type":"object","properties":{"key":{"type":"string"}},"required":["key"],
                          "additionalProperties":False},"strict":True}
    payload={"model":"giga4-708b","input":[{"role":"user","content":"Ответь только числом: 17 + 26."}],
             "stream":True,"reasoning":{"effort":"medium"},"max_output_tokens":512}
    try:
        if args.search:
            search_roundtrip(base)
            if not args.tools:
                return
        check(send(base,payload),"43");print("PASS: streaming text and reasoning-effort compatibility")
        if args.tools:
            old={"role":"user","content":"Вызови get_value с key=fixture."}
            cards=dict(payload,input=[old],tools=[schema])
            calls=check(send(base,dict(cards,tool_choice="required")),None)
            if len(calls)!=1 or calls[0].get("name")!="get_value":raise RuntimeError("Unexpected tool call")
            call=calls[0]
            replay={"type":"function_call","name":call["name"],"call_id":call["call_id"],"arguments":call["arguments"]}
            output={"type":"function_call_output","call_id":call["call_id"],"output":"42"}
            follow={"role":"user","content":"Выведи только число из результата инструмента."}
            check(send(base,dict(cards,input=[old,replay,output,follow],tool_choice="none")),"42")
            print("PASS: function call and tool-result continuation")
    except urllib.error.HTTPError as exc:
        hint = {401: "Check the Cloud.ru key.", 403: "Check access to GigaChat 4 708B.",
                429: "Check Cloud.ru quota and rate limits.", 503: "Check local adapter readiness."}
        raise SystemExit(f"Gateway returned HTTP {exc.code}. " +
                         hint.get(exc.code, "Check the model and gateway configuration.")) from None
    except (OSError, http.client.HTTPException, ValueError, AttributeError, KeyError, TypeError):
        raise SystemExit("Gateway unavailable or invalid response") from None
    except RuntimeError as exc:
        raise SystemExit(str(exc)) from None

if __name__=="__main__":main()
