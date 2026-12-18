"""Count SSE events and retain only allowlisted, unmodified usage counters."""
import json


TOKEN_FIELDS = (
    "prompt_tokens", "completion_tokens", "input_tokens", "output_tokens", "total_tokens",
    "cached_tokens", "cached_input_tokens", "cache_read_input_tokens", "cache_write_input_tokens",
    "cache_creation_input_tokens", "reasoning_tokens", "reasoning_output_tokens",
)
TOKEN_DETAILS = {
    "prompt_tokens_details": "cached_tokens",
    "input_tokens_details": "cached_tokens",
    "completion_tokens_details": "reasoning_tokens",
    "output_tokens_details": "reasoning_tokens",
}


def token_count(value):
    # Reject booleans, strings, negative values and arbitrarily large integers.
    return type(value) is int and 0 <= value <= 2**63 - 1


def usage_shape(usage):
    """Preserve field names and nesting. Missing counts are unknown, not zero."""
    if not isinstance(usage, dict):
        return {}
    result = {key: usage[key] for key in TOKEN_FIELDS if token_count(usage.get(key))}
    for section, key in TOKEN_DETAILS.items():
        details = usage.get(section)
        if isinstance(details, dict) and token_count(details.get(key)):
            result[section] = {key: details[key]}
    return result


class StreamShape:
    MAX_LINE_BYTES = 2_000_000

    def __init__(self, style):
        self.style = style
        self.buffer = bytearray()
        self.discard_line = False
        self.count = {
            "frames": 0, "visible_delta": 0, "visible_done": 0,
            "reasoning_delta": 0, "tool_events": 0, "complete": False,
            "end_reasons": {}, "oversized_lines": 0,
        }

    def feed(self, chunk):
        # A chunk may contain many lines or a fragment of one oversized line.
        # Resume parsing only *after* the newline, never inside discarded data.
        start = 0
        while start < len(chunk):
            newline = chunk.find(b"\n", start)
            end = len(chunk) if newline < 0 else newline
            if not self.discard_line:
                if len(self.buffer) + (end - start) > self.MAX_LINE_BYTES:
                    self.buffer.clear()
                    self.discard_line = True
                    self.count["oversized_lines"] += 1
                else:
                    self.buffer.extend(chunk[start:end])
            if newline < 0:
                return
            if self.buffer.startswith(b"data:"):
                self.data(self.buffer[5:].strip())
            self.buffer.clear()
            self.discard_line = False
            start = newline + 1

    def data(self, data):
        if data == b"[DONE]":
            self.count["complete"] = True
            return
        try:
            event = json.loads(data)
        except (ValueError, RecursionError):
            return
        if not isinstance(event, dict):
            return
        c = self.count
        c["frames"] += 1
        source = event if self.style == "cloud" else event.get("response")
        usage = usage_shape(source.get("usage")) if isinstance(source, dict) else {}
        if usage:
            # Usage frames are snapshots. Adding them would double-count repeated totals.
            c["usage"] = usage
        if self.style == "cloud":
            choices = event.get("choices")
            if not isinstance(choices, list):
                return
            for choice in choices:
                if not isinstance(choice, dict):
                    continue
                delta = choice.get("delta")
                if isinstance(delta, dict):
                    c["visible_delta"] += bool(isinstance(delta.get("content"), str) and delta["content"])
                    c["reasoning_delta"] += bool(delta.get("reasoning_content"))
                    c["tool_events"] += bool(delta.get("tool_calls") or delta.get("function_call"))
                finish = choice.get("finish_reason")
                if finish in ("stop", "length", "tool_calls", "function_call", "content_filter"):
                    c["end_reasons"][finish] = c["end_reasons"].get(finish, 0) + 1
        else:
            kind = event.get("type")
            if kind == "response.output_text.delta" and event.get("delta"):
                c["visible_delta"] += 1
            if kind == "response.output_text.done" and event.get("text"):
                c["visible_done"] += 1
            if kind in ("response.reasoning_text.delta", "response.reasoning_summary_text.delta"):
                c["reasoning_delta"] += 1
            if kind in ("response.function_call_arguments.delta", "response.function_call_arguments.done"):
                c["tool_events"] += 1
            if kind == "response.output_item.done" and isinstance(event.get("item"), dict):
                if event["item"].get("type") == "tool_search_call":
                    c["tool_search_calls"] = c.get("tool_search_calls", 0) + 1
            if kind == "response.completed":
                c["complete"] = True
