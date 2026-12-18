"""Synthetic Chat Completions endpoint. Used only inside a disposable test container."""
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
from pathlib import Path


class Chat(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        key = Path("/run/secrets/cloud_ru_api_key").read_text().strip()
        if (self.path != "/v1/chat/completions" or not key.startswith("local-fixture-")
                or not key.endswith("-rotated")
                or self.headers.get("Authorization") != "Bearer " + key):
            return self.send_error(401)
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if (body.get("model") != "GigaChat/GigaChat-4-708B-A41" or not body.get("stream")
                or "reasoning_effort" in body or not body.get("messages")):
            return self.send_error(422)
        if len(body.get("tools") or []) > 100:
            return self.send_error(400)

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        frame = {"object": "chat.completion.chunk", "id": "chatcmpl-test",
                 "created": 1740000000, "model": body["model"]}
        for delta, finish in (({"role": "assistant", "content": "43"}, None), ({}, "stop")):
            choices = [{"index": 0, "delta": delta, "finish_reason": finish}]
            self.wfile.write(b"data: " + json.dumps(dict(frame, choices=choices)).encode() + b"\n\n")
        usage = {"prompt_tokens": 20, "completion_tokens": 1, "total_tokens": 21}
        self.wfile.write(b"data: " + json.dumps(dict(frame, choices=[], usage=usage)).encode())
        self.wfile.write(b"\n\ndata: [DONE]\n\n")
        print("replied", flush=True)


if __name__ == "__main__":
    with HTTPServer(("127.0.0.1", 19763), Chat) as server:
        print("ready", flush=True)
        server.serve_forever()
