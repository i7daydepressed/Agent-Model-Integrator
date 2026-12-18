"""Opt-in shape-only HTTPX trace for the exact Cloud.ru model endpoint."""
import json
import os
import secrets

DEST = os.getenv("GIGABRIDGE_UPSTREAM_AUDIT_FILE")
COMPAT = os.getenv("GIGABRIDGE_ASSISTANT_TAIL_COMPAT") == "1"
ROLES = frozenset(("developer", "system", "user", "assistant", "tool", "function"))
TOP = frozenset(("model", "messages", "tools", "tool_choice", "tool_config", "functions",
                 "thinking_functions", "stream", "parallel_tool_calls", "reasoning_effort"))
MSG = frozenset(("role", "content", "name", "tool_calls", "tool_call_id", "function_call",
                 "functions", "thinking_functions", "reasoning_content", "prefix"))

def content_shape(value):
    if isinstance(value, str):
        return "nonempty_text" if value.strip() else "empty_text"
    if isinstance(value, list):
        return {"parts": len(value), "text_parts": sum(
            isinstance(x, dict) and x.get("type") == "text" for x in value)}
    return "absent_or_other"

def compact_bytes(items):
    """Compact JSON size, independent of the HTTP client's whitespace and escaping."""
    if not isinstance(items, list):
        return 0
    return len(json.dumps(items, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))

def description_bytes(value):
    """Count UTF-8 text in tool and parameter descriptions, including repeated text."""
    total = 0
    pending = [value]
    while pending:
        item = pending.pop()
        if isinstance(item, dict):
            description = item.get("description")
            if isinstance(description, str):
                total += len(description.encode("utf-8"))
            pending.extend(item.values())
        elif isinstance(item, list):
            pending.extend(item)
    return total

def shape(body):
    if not isinstance(body, dict):
        return {}
    rows = body.get("messages")
    tools = body.get("tools")
    return {
        "fields": sorted(TOP.intersection(body)),
        "count": len(rows) if isinstance(rows, list) else 0,
        "tools": len(tools) if isinstance(tools, list) else 0,
        "messages_bytes": compact_bytes(rows),
        "tools_bytes": compact_bytes(tools),
        "tool_description_bytes": description_bytes(tools) if isinstance(tools, list) else 0,
        "messages": [{
            "role": row.get("role") if isinstance(row.get("role"), str) and row["role"] in ROLES else "other",
            "fields": sorted(MSG.intersection(row)),
            "call_id_present": bool(row.get("tool_call_id")),
            "content_shape": content_shape(row.get("content")),
            "calls": len(row["tool_calls"]) if isinstance(row.get("tool_calls"), list) else 0,
        } for row in rows[-80:] if isinstance(row, dict)] if isinstance(rows, list) else [],
    }

def write(value):
    if not DEST:
        return
    try:
        fd = os.open(DEST, os.O_CREAT | os.O_WRONLY | os.O_APPEND | os.O_NOFOLLOW, 0o600)
        try:
            os.write(fd, (json.dumps(value, separators=(",", ":")) + "\n").encode())
        finally:
            os.close(fd)
    except OSError:
        pass

def adapt_assistant_tail(body):
    """Disable only new auto-tools on assistant continuation requests."""
    if not isinstance(body, dict) or body.get("model") != "GigaChat/GigaChat-4-708B-A41":
        return body
    rows = body.get("messages")
    if (body.get("tool_choice", "auto") == "auto" and body.get("tools") and isinstance(rows, list)
            and rows and isinstance(rows[-1], dict) and rows[-1].get("role") == "assistant"
            and not rows[-1].get("tool_calls") and not rows[-1].get("function_call")):
        return dict(body, tool_choice="none")
    return body

def before(request):
    dest = request.url
    if (request.method != "POST" or dest.scheme != "https" or dest.host != "foundation-models.api.cloud.ru"
            or dest.path != "/v1/chat/completions"):
        return None, request
    trace = secrets.token_hex(6) if DEST else None
    changed = False
    try:
        body = json.loads(request.content)
        if COMPAT:
            adapted = adapt_assistant_tail(body)
            if adapted is not body:
                headers = httpx.Headers(request.headers)
                headers.pop("content-length", None)
                request = httpx.Request(request.method, request.url, headers=headers,
                                        content=json.dumps(adapted).encode(), extensions=request.extensions)
                body = adapted
                changed = True
        details = shape(body) if DEST else {}
    except (TypeError, ValueError, RecursionError, httpx.RequestNotRead):
        details = {"body_not_buffered_or_invalid": True}
    if trace:
        write({"trace": trace, "shape": details, "assistant_tail_compat": changed,
               "request_bytes": int(request.headers.get("Content-Length", "0"))})
    return trace, request

if DEST or COMPAT:
    import httpx
    _async_send = httpx.AsyncClient.send
    _sync_send = httpx.Client.send

    from stream_shape import StreamShape

    class AsyncShapeStream(httpx.AsyncByteStream):
        def __init__(self, wrapped, trace):
            self.wrapped, self.trace, self.stats = wrapped, trace, StreamShape("cloud")
        async def __aiter__(self):
            try:
                async for part in self.wrapped:
                    self.stats.feed(part)
                    yield part
            finally:
                write({"trace": self.trace, "events": self.stats.count})
        async def aclose(self):
            await self.wrapped.aclose()

    class SyncShapeStream(httpx.SyncByteStream):
        def __init__(self, wrapped, trace):
            self.wrapped, self.trace, self.stats = wrapped, trace, StreamShape("cloud")
        def __iter__(self):
            try:
                for part in self.wrapped:
                    self.stats.feed(part)
                    yield part
            finally:
                write({"trace": self.trace, "events": self.stats.count})
        def close(self):
            self.wrapped.close()

    def observe(response, trace, wrapper):
        if not trace:
            return
        write({"trace": trace, "status": response.status_code})
        if "text/event-stream" not in response.headers.get("Content-Type", ""):
            return
        if response.headers.get("Content-Encoding", "identity").lower() != "identity":
            write({"trace": trace, "stream_unobserved": "content_encoding"})
            return
        if response.is_stream_consumed:
            stats = StreamShape("cloud")
            stats.feed(response.content)
            write({"trace": trace, "events": stats.count})
        else:
            response.stream = wrapper(response.stream, trace)

    async def audited_async(self, request, *args, **kwargs):
        trace, request = before(request)
        response = await _async_send(self, request, *args, **kwargs)
        observe(response, trace, AsyncShapeStream)
        return response

    def audited_sync(self, request, *args, **kwargs):
        trace, request = before(request)
        response = _sync_send(self, request, *args, **kwargs)
        observe(response, trace, SyncShapeStream)
        return response

    httpx.AsyncClient.send = audited_async
    httpx.Client.send = audited_sync
