"""Reconcile Cloud.ru's split cache counters with the Responses convention."""
import json

from upstream_audit.stream_shape import token_count


def normalize_usage(usage):
    """Return a copy only for the split convention observed on this 708B route."""
    if not isinstance(usage, dict):
        return usage
    details = usage.get("input_tokens_details")
    cached = details.get("cached_tokens") if isinstance(details, dict) else None
    fresh, output, total = (usage.get(k) for k in ("input_tokens", "output_tokens", "total_tokens"))
    if not all(map(token_count, (cached, fresh, output, total))):
        return usage
    if not cached or total != fresh + output or not token_count(total + cached):
        return usage
    return dict(usage, input_tokens=fresh + cached, total_tokens=total + cached)


def normalize_response(data, *, event=False):
    """Change only the final numeric usage. Pass unknown and invalid frames through."""
    if b'"cached_tokens"' not in data:
        return data
    try:
        doc = json.loads(data)
        if not isinstance(doc, dict):
            return data
        if event and doc.get("type") != "response.completed":
            return data
        response = doc.get("response") if event else doc
        if not isinstance(response, dict):
            return data
        raw = response.get("usage")
        adjusted = normalize_usage(raw)
        if adjusted is raw:
            return data
        response["usage"] = adjusted
        return json.dumps(doc, separators=(",", ":"), allow_nan=False).encode()
    except (ValueError, RecursionError):
        return data


def response_chunks(response, is_sse, json_response, normalize, max_bytes):
    """Bound buffering to one SSE line or a small JSON response, never a whole stream."""
    if normalize and is_sse:
        continuation = False
        while line := response.readline(max_bytes + 1):
            complete = line.endswith(b"\n")
            if not continuation and complete and line.startswith(b"data:") and b'"cached_tokens"' in line:
                raw = line[5:].strip()
                updated = normalize_response(raw, event=True)
                if updated is not raw:
                    ending = b"\r\n" if line.endswith(b"\r\n") else b"\n"
                    line = b"data: " + updated + ending
            yield line
            continuation = not complete
        return
    if normalize and json_response:
        body = response.read(max_bytes + 1)
        if len(body) <= max_bytes:
            yield normalize_response(body)
            return
        yield body
    while chunk := response.read1(65536):
        yield chunk
