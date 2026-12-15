# MCP over Streamable HTTP

`dossier serve` mounts the same MCP server that `dossier mcp` serves over stdio at `/mcp` on the HTTP host. It speaks the MCP 2025-06-18 Streamable HTTP transport and keeps accepting the protocol versions `2025-06-18`, `2025-03-26` and `2024-11-05`. Every JSON-RPC method still runs through the single transport-neutral `McpServer.Handle` implementation; the HTTP layer only owns sessions, SSE framing/replay, authentication and tracing. The web UI and its `/api/*` routes are unchanged.

Back to the [README](../README.md). The stdio surface and the rest of the CLI are in [cli](cli.md).

## Endpoints

| Request | What it does |
| --- | --- |
| `POST /mcp` | Accepts one JSON-RPC request or notification. Requires `Content-Type: application/json` (`415` otherwise) and an `Accept` header that allows `application/json` or `text/event-stream` (`406` otherwise). A request that accepts `text/event-stream` (including `Accept: application/json, text/event-stream`) gets one SSE response event whose `id` is replayable; otherwise the response is a single JSON body (`application/json`). A notification (no `id`) gets `202 Accepted` with an empty body. |
| `GET /mcp` | Opens a long-lived SSE stream (`text/event-stream`; `Accept` must allow it, else `406`) for server-to-client messages. The stream starts with a `: connected` comment and sends `: keepalive` comments while idle. |
| `DELETE /mcp` | Ends the session and closes any SSE stream on it. Returns `200`; an unknown session is `404`. |

Session and header rules:

- An `initialize` request creates a new in-memory session and returns its id in the `Mcp-Session-Id` response header. Every later `POST`, `GET` and `DELETE` must carry that header. A missing header is `400` (`missing_session`); an unknown, expired or deleted session is `404` (`session_not_found`).
- The `MCP-Protocol-Version` header is validated on requests after `initialize`: if present it must be one of the three supported versions, otherwise `400` (`unsupported_protocol_version`). For compatibility with older clients it may be omitted.
- `Accept` matching is simple: absent or `*/*` accepts both response types; `application/json` requests JSON; `text/event-stream` requests SSE; media ranges with `q=0` are ignored.
- JSON-RPC errors return the normal MCP error object. Malformed JSON and non-object JSON are `400` with the core's `-32700` / `-32600` response; an unsupported HTTP verb on `/mcp` is `405` with `Allow: GET, POST, DELETE`.
- Requests inside one session may run concurrently. Each session has its own `McpServer` (so `clientInfo.name` provenance is per-session), and the session replay log, session registry and shared MCP server state are thread-safe.
- `Last-Event-ID` on `GET /mcp` resumes from a buffered event id. Every SSE response event has `id: <n>`, `event: message` and one-line `data: <json>`; ids increase monotonically per session. With `Last-Event-ID: 0` the server replays everything still retained; with no header the GET stream starts at the current tail and receives only new server events.

## Sessions and resumption limits

Sessions live only in process memory. This is a single-process deployment feature: multiple replicas need **sticky routing by `Mcp-Session-Id`** (route every request for a session, including the `GET` SSE stream and `DELETE`, to the same replica). If a request lands on another replica it gets `404 session_not_found` and the client must `initialize` again. There is no shared session store and no cluster coordination.

| Limit | Default | Notes |
| --- | --- | --- |
| Session idle timeout | 30 minutes | A session with no request, SSE event or keepalive for this long is closed. Server configuration uses the same defaults. |
| Background cleanup | 1 minute | Expired sessions are discovered lazily too; the background sweep emits the session-close span and frees memory. |
| Active sessions | 1,024 | A new `initialize` past the cap gets `503 busy`. |
| Request body | 1 MiB | Larger bodies get `413 payload_too_large`. |
| SSE keepalive | 15 seconds | Idle `GET /mcp` streams write a comment; an open stream also refreshes the session's idle clock. |
| Replay buffer count | 256 events | Oldest events are dropped first. |
| Replay buffer bytes | 1 MiB | UTF-8 payload bytes of the `data` (the JSON-RPC message). |
| Replay buffer age | 5 minutes | Events older than this are pruned whenever a new event is appended to the buffer. |

If `Last-Event-ID` points before the oldest retained event, replay returns only the events still in the buffer (there is no reset frame on `/mcp`); the client must reconcile from the next state read or re-initialize. The buffer stores events that were sent over SSE for the session (streamed `POST` responses and any future server-initiated messages). `POST` responses returned as plain JSON are not added to the replay log. A `DELETE` or idle expiry closes open SSE streams and clears the session.

## Bearer-token authentication

Authentication is opt-in. It is **caller authentication for audit and access control of the endpoint, not per-user authorization of facts**: the store stays org-wide and a valid token does not narrow what `search` or `compile_dossier` can read. Dossier is a resource server only; it is not an OAuth authorization server, has no dynamic client registration and does not issue tokens.

Configure it with CLI flags or environment variables on `dossier serve`:

| Flag | Environment variable | Meaning |
| --- | --- | --- |
| `--issuer <url>` | `DOSSIER_MCP_ISSUER` | OIDC issuer URL. Discovery is fetched from `<issuer>/.well-known/openid-configuration`. Must be `https` unless it is a loopback URL (for local tests). |
| `--audience <value>` | `DOSSIER_MCP_AUDIENCE` | Required `aud` claim. |
| `--required-scope <scope>` | `DOSSIER_MCP_REQUIRED_SCOPE` | Optional. The token must carry this scope in `scope` (space-separated string) or `scp`. |
| `--required-role <role>` | `DOSSIER_MCP_REQUIRED_ROLE` | Optional. The token must carry this role in `role` or `roles`. |

Auth is enabled as soon as any of those settings is present (flags override environment variables). Both issuer and audience are then required; a partial or invalid configuration refuses to start rather than falling back to unauthenticated mode. Any missing, malformed, expired, wrong-issuer, wrong-audience, wrong-signature, wrong-scope or wrong-role token gets `401` with a `WWW-Authenticate: Bearer realm="dossier", ...` challenge (and `error`/`error_description` when applicable). Discovery/JWKS fetch failures, metadata whose `issuer` does not match the configured issuer, or a JWKS with no usable asymmetric keys reject the request (`401`): there is no fail-open path.

Token parsing, JWK parsing and signature/issuer/audience/lifetime validation use `Microsoft.IdentityModel.JsonWebTokens` (8.25.0) with `Microsoft.Bcl.Cryptography` pinned at 10.0.16; Dossier does not hand-roll JWT verification. Accepted algorithms are RS256/384/512, PS256/384/512 and ES256/384/512. Discovery and signing keys are cached for 5 minutes; a token naming an unknown `kid` (rotation) or a failed validation triggers a forced refresh, rate-limited by a 5-second cooldown. Tokens and `Authorization` headers are never logged, traced or stored.

Binding stays loopback (`127.0.0.1`, plus `localhost` under the same rules as the web UI) by default. `--bind <IP>` selects another bind address. Binding to any non-loopback address without bearer authentication is refused at startup with a clear error; with auth configured, `/mcp` and the web UI are served on that address (the `Host` header loopback guard applies only to loopback binds). `--bind` accepts an IP address, not a hostname.

## Telemetry

Dossier creates one `ActivitySource`:

- name `Dossier`, version `AppVersion.Current` (the build version, e.g. `0.1.0`).

Instrumentation:

- Every inbound HTTP request is an `ActivityKind.Server` span named `<METHOD> <path>` (no query string), with standard HTTP attributes (`http.request.method`, `url.path`, `url.scheme`, `server.address`, `server.port`, `http.route`, `network.protocol.version`, `client.address`, `http.response.status_code`). Incoming W3C `traceparent` / `tracestate` headers are parsed into the parent `ActivityContext`, so the span continues the caller's trace.
- Each MCP JSON-RPC method is an internal span `mcp.<method>` with `mcp.method.name`, `rpc.system`, `rpc.jsonrpc.version` and `jsonrpc.request.id` (when the id is a scalar). Notification methods are spanned too.
- `tools/call` adds an internal `mcp.tool` span with `mcp.tool.name` (the tool name), parented under the method span.
- Session create is `mcp.session.create`, session close is `mcp.session.close` (with `mcp.session.close_reason`: `client_delete`, `idle_timeout`, `server_shutdown`, `initialize_failed` or `closed`), and the GET SSE stream lifetime is `mcp.sse.stream`. All carry `mcp.session.id`; the SSE span also records `mcp.sse.events_sent` and `mcp.sse.resumed_from` when resuming.
- Errors set `ActivityStatusCode.Error` and add an `exception` event with a safe `exception.type` and generic message. The instrumentation never records fact text, query text, tool arguments or results, bearer tokens or `Authorization` headers. An authenticated request records only the token's non-secret subject (or `client_id`) on the inbound HTTP span as `enduser.id`.

Enable stderr span output with `DOSSIER_TRACE=1` (also `true` or `yes`). Spans are written to stderr only; stdout remains free of anything except protocol messages for `dossier mcp` stdio mode. `DOSSIER_TRACE` is opt-in; without it only an attached `ActivityListener` sees the spans. The stderr writer prints only the HTTP/MCP/exception attributes listed above.

## Quick smoke

```sh
DOSSIER_DB=./dossier.db dossier serve --port 8787 &
curl -sS -D - -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json' \
  --data '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"0"}}}'
# copy the Mcp-Session-Id response header into $SID
curl -sS -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json' \
  -H "Mcp-Session-Id: $SID" -H 'MCP-Protocol-Version: 2025-06-18' \
  --data '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
curl -sS -N -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: text/event-stream' \
  -H "Mcp-Session-Id: $SID" -H 'MCP-Protocol-Version: 2025-06-18' \
  --data '{"jsonrpc":"2.0","id":3,"method":"ping"}'
curl -sS -N http://127.0.0.1:8787/mcp \
  -H 'Accept: text/event-stream' -H "Mcp-Session-Id: $SID" -H 'Last-Event-ID: 0'
curl -sS -X DELETE http://127.0.0.1:8787/mcp -H "Mcp-Session-Id: $SID"
```
