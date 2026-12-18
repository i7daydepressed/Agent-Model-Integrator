"""Synthetic fixtures for both sides of GigaBridge. No live services required."""
import json
import unittest

from upstream_audit.sitecustomize import shape
from upstream_audit.stream_shape import StreamShape


def frame(event):
    return b"data: " + json.dumps(event, ensure_ascii=False).encode("utf-8") + b"\r\n\r\n"


class ShapeTests(unittest.TestCase):
    def test_measures_whole_arrays_without_logging_contents(self):
        secret = "PRIVATE_FIXTURE"
        messages = [{"role": "user", "content": secret + " текст\n"}] * 81
        tools = [{"type": "function", "function": {
            "name": secret,
            "description": "Я\n",
            "parameters": {"properties": {"arg": {"description": "🧪"}}},
        }}] * 2
        summary = shape({"messages": messages, "tools": tools})
        self.assertEqual(summary["count"], 81)
        self.assertEqual(len(summary["messages"]), 80)
        self.assertEqual(summary["tools"], 2)
        self.assertEqual(summary["tool_description_bytes"], 2 * (2 + 1 + 4))
        for key, items in (("messages_bytes", messages), ("tools_bytes", tools)):
            payload = json.dumps(items, ensure_ascii=False, separators=(",", ":"))
            self.assertEqual(summary[key], len(payload.encode("utf-8")))
        self.assertNotIn(secret, json.dumps(summary))
        self.assertNotIn("🧪", json.dumps(summary, ensure_ascii=False))

    def test_sizes_distinguish_missing_and_empty_arrays(self):
        self.assertEqual(shape({})["messages_bytes"], 0)
        self.assertEqual(shape({"tools": []})["tools_bytes"], 2)
        self.assertEqual(shape({"tools": {"description": "ignored"}})["tool_description_bytes"], 0)


class StreamTests(unittest.TestCase):
    def test_cloud_usage_in_separate_frame_and_chunked_utf8(self):
        secret = "PRIVATE_FIXTURE"
        usage = {"prompt_tokens": 412, "completion_tokens": 30, "total_tokens": 442,
                 "prompt_tokens_details": {"cached_tokens": 312145},
                 "completion_tokens_details": {"reasoning_tokens": 17}}
        wire = frame({"id": secret, "choices": [{
            "delta": {"content": "текст " + secret, "reasoning_content": secret,
                      "tool_calls": [{"function": {"name": secret, "arguments": secret}}]},
            "finish_reason": "tool_calls",
        }]})
        wire += frame({"usage": {"total_tokens": 2}})
        wire += frame({"choices": [], "usage": dict(usage, id=secret, extra=secret)})
        wire += b"data: [DONE]\n\n"
        stats = StreamShape("cloud")
        for index in range(len(wire)):
            stats.feed(wire[index:index + 1])
        self.assertEqual(stats.count["usage"], usage)
        self.assertEqual(stats.count["frames"], 3)
        for key in ("visible_delta", "reasoning_delta", "tool_events"):
            self.assertEqual(stats.count[key], 1)
        self.assertEqual(stats.count["end_reasons"], {"tool_calls": 1})
        self.assertTrue(stats.count["complete"])
        self.assertNotIn(secret, json.dumps(stats.count))

    def test_responses_only_allowlisted_integer_fields(self):
        secret = "PRIVATE_FIXTURE"
        usage = {
            "input_tokens": 750, "output_tokens": 0, "total_tokens": 750,
            "input_tokens_details": {"cached_tokens": 0, "extra": 72, secret: secret},
            "output_tokens_details": {"reasoning_tokens": 0, "id": secret},
            "id": 83, "name": secret, "unknown": 5, "cache_read_input_tokens": False,
            "cached_input_tokens": -1, "cache_write_input_tokens": 3.7,
            "cache_creation_input_tokens": 2**64, "reasoning_tokens": "42",
        }
        stats = StreamShape("codex")
        stats.feed(frame({"type": "response.output_text.delta", "delta": secret})
                   + frame({"type": "response.output_text.done", "text": secret})
                   + frame({"type": "response.reasoning_text.delta", "delta": secret})
                   + frame({"type": "response.function_call_arguments.done", "arguments": secret})
                   + frame({"type": "response.completed",
                            "response": {"id": secret, "usage": usage, "output": [secret]}}))
        self.assertEqual(stats.count["usage"], {
            "input_tokens": 750, "output_tokens": 0, "total_tokens": 750,
            "input_tokens_details": {"cached_tokens": 0},
            "output_tokens_details": {"reasoning_tokens": 0},
        })
        self.assertTrue(stats.count["complete"])
        for key in ("visible_delta", "visible_done", "reasoning_delta", "tool_events"):
            self.assertEqual(stats.count[key], 1)
        self.assertNotIn(secret, json.dumps(stats.count))

    def test_skip_oversized_lines_and_resynchronize(self):
        stats = StreamShape("cloud")
        stats.MAX_LINE_BYTES = 64
        stats.feed(b"data: " + b"x" * 58)
        self.assertEqual(len(stats.buffer), 64)
        stats.feed(b"x" * 4000)
        self.assertEqual(len(stats.buffer), 0)
        stats.feed(b"data: [DONE]\n" + b"x" * 4000 + b"\n" +
                   frame({"usage": {"prompt_tokens": 8}}))
        self.assertFalse(stats.count["complete"])
        self.assertEqual(stats.count["oversized_lines"], 2)
        self.assertEqual(stats.count["usage"], {"prompt_tokens": 8})
        self.assertEqual(stats.count["frames"], 1)

    def test_search_calls_counted_once_without_arguments(self):
        stats = StreamShape("codex")
        item = {"type": "tool_search_call", "arguments": {"query": "PRIVATE"}}
        for kind in ("response.output_item.added", "response.output_item.done"):
            stats.feed(frame({"type": kind, "item": item}))
        self.assertEqual(stats.count["tool_search_calls"], 1)
        self.assertNotIn("PRIVATE", json.dumps(stats.count))

    def test_malformed_events_dont_break_diagnostics(self):
        wire = b"data: \xff\n" + b"data: " + b"[" * 3000 + b"]" * 3000 + b"\n"
        wire += frame({"response": 17, "choices": 1, "usage": "invalid"})
        wire += frame({"choices": [False, {}, {"delta": ["invalid"]}],
                       "usage": {"input_tokens_details": [], "total_tokens": True}})
        for style in ("cloud", "codex"):
            stats = StreamShape(style)
            stats.feed(wire + b"data: [DONE]\r\n")
            self.assertNotIn("usage", stats.count)
            self.assertTrue(stats.count["complete"])


if __name__ == "__main__":
    unittest.main()
