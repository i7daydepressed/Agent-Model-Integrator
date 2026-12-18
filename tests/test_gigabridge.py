import contextlib
import http.client
import io
import json
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import Mock

from gigabridge import adapt, catalog, handler_for, model_request, private_prefix, read_key, shape

class UnitTests(unittest.TestCase):
    def test_reasoning_effort_only(self):
        original={"reasoning":{"effort":"medium","summary":"auto"},
                  "tools":[{"type":"function","name":"fixture"}],
                  "input":[{"type":"function_call_output","output":"42"}]}
        changed=adapt(original)
        self.assertEqual(changed["reasoning"], {"summary":"auto"})
        self.assertEqual(original["reasoning"]["effort"], "medium")
        self.assertEqual(changed["input"], original["input"])
        self.assertEqual(changed["tools"], original["tools"])
        self.assertEqual(adapt({"reasoning":{"effort":"low"},"reasoning_effort":"low"}), {})
    def test_remove_verbosity_keep_response_format(self):
        original = {"verbosity":"medium", "text":{"verbosity":"low","format":{"type":"json_object"}},
                    "input":"fixture"}
        self.assertEqual(adapt(original), {"text":{"format":{"type":"json_object"}},"input":"fixture"})
        self.assertEqual(original["text"]["verbosity"], "low")
        self.assertEqual(adapt({"text":{"verbosity":"medium"}}), {})
    def test_diagnostics_exclude_values(self):
        value="PRIVATE_FIXTURE_ONLY"
        msg={"type":"message","role":value,"content":[{"type":value,"text":value}],"id":value,value:True}
        got=shape({"input":[msg],"tools":[{"type":"function","name":value}],value:True})
        self.assertNotIn(value, json.dumps(got))
        self.assertEqual(got["tool_count"],1)
        self.assertEqual(got["input"][0]["fields"],["content","id","role","type"])
    def test_client_effort_is_allowlisted_before_adaptation(self):
        self.assertEqual(shape({})["client_effort"], "omitted")
        self.assertEqual(shape({"reasoning_effort":"low"})["client_effort"], "low")
        self.assertEqual(shape({"reasoning":{"effort":"none"}})["client_effort"], "none")
        for value in ("PRIVATE", {"key":"PRIVATE"}, ["PRIVATE"]):
            got = shape({"reasoning":{"effort":value}})
            self.assertEqual(got["client_effort"], "other")
            self.assertNotIn("PRIVATE", json.dumps(got))
    def test_unpaired_outputs_are_counted_not_removed(self):
        messages = [{"type":"function_call","call_id":"secret_pair"},
                    {"type":"function_call_output","call_id":"secret_pair"},
                    {"type":"function_call_output","call_id":"secret_orphan"},
                    {"type":"function_call_output","id":"secret_metadata","name":"secret_name"}]
        got = shape({"input":messages})
        self.assertEqual((got["paired_outputs"], got["outputs_without_inline_call"]),(1,1))
        self.assertEqual(got["outputs_without_call_id"],1)
        self.assertNotIn("secret_",json.dumps(got))
        self.assertEqual(adapt({"input":messages})["input"],messages)
    def test_upstream_diagnostics_are_shape_only(self):
        from upstream_audit.sitecustomize import shape as upstream_shape
        secret = "only-a-synthetic-secret"
        got = upstream_shape({"model": secret, "unknown": secret,
                              "tools": [{"name": secret}],
                              "messages": [{"role": "assistant", "content": secret, "functions": [secret]},
                                           {"role": "tool", "tool_call_id": secret, "content": secret},
                                           {"role": secret, secret: secret}]})
        self.assertNotIn(secret, json.dumps(got))
        self.assertEqual(got["messages"][1], {"role":"tool","fields":["content","role","tool_call_id"],
                                              "call_id_present":True,"calls":0,"content_shape":"nonempty_text"})
        self.assertEqual(got["messages"][2]["role"], "other")
    def test_assistant_tail_compatibility_is_narrow(self):
        from upstream_audit.sitecustomize import adapt_assistant_tail
        body = {"model":"GigaChat/GigaChat-4-708B-A41", "tools":[{}], "tool_choice":"auto",
                "messages":[{"role":"user","content":"test"},{"role":"assistant","content":"partial"}]}
        got = adapt_assistant_tail(body)
        self.assertEqual(got, dict(body, tool_choice="none"))
        self.assertEqual(body["tool_choice"], "auto")
        for unchanged in (dict(body, tool_choice="required"), dict(body, model="another-model"),
                          dict(body, messages=[{"role":"user"}]),
                          dict(body, messages=[{"role":"assistant","tool_calls":[{}]}])):
            self.assertIs(adapt_assistant_tail(unchanged), unchanged)
    def test_stream_audit_counts_and_does_not_store_text(self):
        from upstream_audit.stream_shape import StreamShape
        cloud=StreamShape("cloud")
        cloud.feed(b'data: {"choices":[{"delta":{"content":"sec')
        cloud.feed(b'ret"}}]}\n\ndata: [DONE]\n')
        self.assertEqual(cloud.count["visible_delta"],1)
        self.assertTrue(cloud.count["complete"])
        self.assertNotIn("secret",json.dumps(cloud.count))
        codex=StreamShape("codex")
        codex.feed(b'data: {"type":"response.completed"}\n\n')
        self.assertEqual(codex.count["visible_delta"],0)
        self.assertTrue(codex.count["complete"])
    def test_fixed_model_pin_is_explicit(self):
        body = {"model":"gpt-fixture","input":"private content"}
        self.assertEqual(model_request(body), (None, False))
        self.assertEqual(model_request(body, True), (dict(body, model="giga4-708b"), True))
        self.assertEqual(body["model"], "gpt-fixture")
        self.assertEqual(model_request({"model":"curl arbitrary"}, True), (None, False))
        self.assertEqual(model_request({"input":"test"}, True), (None, False))
    def test_routes_and_key_modes(self):
        with tempfile.TemporaryDirectory() as d:
            root=Path(d); state=root/"state"
            self.assertEqual(private_prefix(state),private_prefix(state))
            self.assertEqual((state/"route").stat().st_mode&0o777,0o600)
            key=root/"secret";key.write_text('CLOUD_RU_API_KEY="fixture"\n')
            key.chmod(0o644)
            with self.assertRaises(ValueError):read_key(key)
            key.chmod(0o600)
            self.assertEqual(read_key(key),"fixture")
    def test_single_catalog(self):
        entries = catalog()["models"]
        self.assertEqual([m["slug"] for m in entries],["giga4-708b"])
        self.assertEqual(entries[0]["display_name"], "GigaChat 4 708B")
        self.assertEqual(entries[0]["default_reasoning_level"], "none")
        self.assertEqual([e["effort"] for e in entries[0]["supported_reasoning_levels"]], ["none"])
        self.assertEqual(entries[0]["supported_reasoning_levels"][0]["description"], "Базовый")

class LocalHTTPTests(unittest.TestCase):
    def test_cancelled_catalog_is_not_logged_as_success(self):
        for error in (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            for diagnostics in (True, False):
                with self.subTest(error=error, diagnostics=diagnostics):
                    cls = handler_for("/private", 0, "unused", diagnostics)
                    handler = Mock(allowed=Mock(side_effect=lambda path: path == "/models"),
                                   json_reply=Mock(side_effect=error("PRIVATE")))
                    with contextlib.redirect_stdout(io.StringIO()) as logs:
                        cls.do_GET(handler)
                    self.assertIs(handler.close_connection, True)
                    if diagnostics:
                        event = json.loads(logs.getvalue())
                        self.assertEqual(event["result"], "disconnected")
                        self.assertNotIn("status", event)
                        self.assertNotIn("PRIVATE", logs.getvalue())
                    else:
                        self.assertEqual(logs.getvalue(), "")

    def test_transport_and_guards(self):
        seen=[]
        class Fixture(BaseHTTPRequestHandler):
            def do_POST(self):
                b=json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                seen.append((self.path,self.headers["Authorization"],b))
                self.send_response(200)
                self.send_header("Content-Type","text/event-stream")
                self.end_headers()
                self.wfile.write(b'data: {"type":"response.completed"}\n\n')
            def log_message(self,*_):pass
        with (ThreadingHTTPServer(("127.0.0.1",0),Fixture) as backend,
              ThreadingHTTPServer(("127.0.0.1",0),handler_for("/private/v1",backend.server_port,"local-test",True)) as bridge,
              contextlib.redirect_stdout(io.StringIO()) as output):
            for srv in (backend,bridge):threading.Thread(target=srv.serve_forever,daemon=True).start()
            def request(method, endpoint, body=None, headers=None):
                conn=http.client.HTTPConnection("127.0.0.1",bridge.server_port)
                try:
                    conn.request(method,endpoint,json.dumps(body) if body is not None else None,headers or {})
                    res=conn.getresponse()
                    return res.status,res.read()
                finally:conn.close()
            try:
                self.assertEqual(request("GET","/v1/models")[0],404)
                self.assertEqual(request("GET","/private/v1/models",headers={"Origin":"https://example.test"})[0],404)
                self.assertEqual(request("GET","/private/v1/models",headers={"Host":"example.test"})[0],404)
                self.assertEqual(request("GET","/private/v1/models")[0],200)
                self.assertEqual(request("GET","/private/v1/models?client_version=0.162.1")[0],200)
                code,error=request("POST","/private/v1/responses",{"model":"wrong"})
                self.assertEqual(code,400)
                self.assertEqual(json.loads(error)["error"]["code"],"unsupported_model")
                body={"model":"giga4-708b","input":"PRIVATE_FIXTURE_ONLY","stream":True,"reasoning":{"effort":"medium"}}
                code,stream=request("POST","/private/v1/responses",body)
                self.assertEqual(code,200)
                self.assertIn(b"response.completed",stream)
                self.assertEqual(seen,[("/v1/responses","Bearer local-test",adapt(body))])
                self.assertNotIn("PRIVATE_FIXTURE_ONLY",output.getvalue())
                events = [json.loads(line) for line in output.getvalue().splitlines()]
                reads = [e for e in events if e.get("event") == "model_catalog_get"]
                self.assertEqual([(e["status"], e["result"]) for e in reads], [(200, "written")] * 2)
                entry, = [e for e in events if "shape" in e]
                self.assertEqual((entry["client_model"], entry["shape"]["client_effort"]), ("primary", "medium"))
                self.assertNotIn("/private", output.getvalue())
            finally:
                for srv in (bridge,backend):srv.shutdown()

if __name__=="__main__":unittest.main()
