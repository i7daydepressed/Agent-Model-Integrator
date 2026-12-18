import contextlib
import io
import unittest
from unittest.mock import patch

import smoke


class SearchTests(unittest.TestCase):
    def setUp(self):
        self.search = {"type": "tool_search_call", "execution": "client", "call_id": "lookup",
                       "arguments": {"query": "get_value"}, "status": "completed"}
        self.call = {"type": "function_call", "name": "get_value", "namespace": "mcp__mock",
                     "call_id": "read", "arguments": '{"key":"fixture"}'}
        done = {"type": "response.completed",
                "response": {"usage": {"input_tokens": 17, "output_tokens": "PRIVATE"}}}
        self.streams = [[{"type": "response.output_item.done", "item": item}, done]
                        for item in (self.search, self.call)]
        self.streams.append([{"type": "response.output_text.delta", "delta": "42"}, done])
        self.stdout = io.StringIO()

    def run_search(self):
        with patch.object(smoke.sys, "argv", ["smoke.py", "--search"]), \
                patch.object(smoke.sys, "stdin", io.StringIO("http://127.0.0.1:4080/PRIVATE/v1\n")), \
                patch.object(smoke, "send", side_effect=self.streams) as send, \
                contextlib.redirect_stdout(self.stdout):
            smoke.main()
        return [request.args[1] for request in send.call_args_list]

    def test_three_requests_with_linked_outputs(self):
        first, second, final = self.run_search()
        self.assertEqual(first["tool_choice"], "required")
        self.assertEqual([t["type"] for t in first["tools"]], ["tool_search"])
        self.assertEqual(second["input"][:-1], first["input"] + [self.search])
        result = second["input"][-1]
        self.assertEqual(result["call_id"], self.search["call_id"])
        self.assertEqual(result["tools"][0]["name"], self.call["namespace"])
        self.assertEqual(result["tools"][0]["tools"][0]["name"], self.call["name"])
        self.assertEqual(final["input"], second["input"] + [self.call, {
            "type": "function_call_output", "call_id": "read", "output": "42"}])
        self.assertEqual(self.stdout.getvalue().count('"input_tokens": 17'), 3)
        self.assertNotIn("PRIVATE", self.stdout.getvalue())

    def test_bad_search_query(self):
        self.search["arguments"] = {"query": "other"}
        with self.assertRaises(SystemExit):
            self.run_search()

    def test_reused_call_id(self):
        self.call["call_id"] = self.search["call_id"]
        with self.assertRaises(SystemExit):
            self.run_search()

    def test_bad_arguments_are_private(self):
        self.call["arguments"] = '{"key":"PRIVATE"}'
        with self.assertRaises(SystemExit) as error:
            self.run_search()
        self.assertNotIn("PRIVATE", self.stdout.getvalue() + str(error.exception))

    def test_missing_completion(self):
        self.streams[-1].pop()
        with self.assertRaises(SystemExit):
            self.run_search()
