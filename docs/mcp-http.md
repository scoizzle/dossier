# MCP over Streamable HTTP

`dossier serve` runs on ASP.NET Core Kestrel (`WebApplication.CreateSlimBuilder`, Native AOT) and mounts the same MCP server that `dossier mcp` serves over stdio at `/mcp`. Both transports are registered once on the official C# MCP SDK (`ModelContextProtocol` / `ModelContextProtocol.AspNetCore` 2.4.1): one shared set of tools, resources, descriptions and input schemas. The HTTP endpoint uses SDK **stateless** Streamable HTTP (`HttpServerSessionMode.Stateless`): there are no MCP sessions, no `Mcp-Session-Id` header, no event store, no replay buffer and no `GET`/`DELETE` session lifecycle. Any request can go to any replica.

Back to the [README](../README.md). The stdio surface and the rest of the CLI are in [cli](cli.md).

## Endpoints

| Request | What it does |
| --- | --- |
| `POST /mcp` | Accepts one JSON-RPC request or notification. Requires `Content-Type: application/json` (`415` otherwise) and an `Accept` header that allows both `application/json` and `text/event-stream` (`406` otherwise; send `Accept: application/json, text/event-stream`). Responses are Streamable HTTP SSE frames (`text/event-stream`, `event: message`, one `data: <json>` line); a notification (no `id`) gets `202 Accepted` with an empty body. |
| `GET /mcp`, `DELETE /mcp`, other verbs | Not part of the stateless transport; `405 Method Not Allowed` with `Allow: POST`. |

Stateless rules:

- An `initialize` request works for older protocol revisions (`2025-06-18`, `2025-03-26`, `2024-11-05`) and returns `serverInfo.name` `dossier`, the build version and the instructions text; it does not create server state and no session header is returned. Newer SDK revisions use the handshake-free per-request metadata path.
- `tools/list`, `tools/call`, `resources/list`, `resources/templates/list` and `resources/read` work on independent requests with no session header and no prior `initialize` on the same connection.
- Malformed JSON gets a JSON-RPC error response (`-32600` from the SDK's HTTP handler); unsupported methods, unknown tools and invalid parameters return normal JSON-RPC errors. Tool-level failures (`fact_not_found`, invalid arguments, and so on) are returned inside a successful `tools/call` result with `isError: true`.
- Each request builds its own stateless MCP session on the shared server registration, so concurrent requests are independent. `clientInfo.name` provenance applies while a session exists (stdio); a later stateless HTTP request has no initialize memory and uses `DOSSIER_AGENT` / `mcp-client`.

## Bearer-token authentication

Authentication is opt-in. It is **caller authentication for audit and access control of the endpoint, not per-user authorization of facts**: the store stays org-wide and a valid token does not narrow what `search` or `compile_dossier` can read. Dossier is a resource server only; it is not an OAuth authorization server, has no dynamic client registration and does not issue tokens.

Configure it with CLI flags or environment variables on `dossier serve`:

| Flag | Environment variable | Meaning |
| --- | --- | --- |
| `--issuer <url>` | `DOSSIER_MCP_ISSUER` | OIDC issuer URL. Discovery is fetched from `<issuer>/.well-known/openid-configuration`. Must be `https` unless it is a loopback URL (for local tests). |
| `--audience <value>` | `DOSSIER_MCP_AUDIENCE` | Required `aud` claim. |
| `--required-scope <scope>` | `DOSSIER_MCP_REQUIRED_SCOPE` | Optional. The token must carry this scope in `scope` (space-separated string) or `scp`. |
| `--required-role <role>` | `DOSSIER_MCP_REQUIRED_ROLE` | Optional. The token must carry this role in `role` or `roles`. |

Auth is enabled as soon as any of those settings is present (flags override environment variables). Both issuer and audience are then required; a partial or invalid configuration refuses to start rather than falling back to unauthenticated mode. When auth is configured every request to `/mcp` requires a valid bearer token; any missing, malformed, expired, wrong-issuer, wrong-audience, wrong-signature, wrong-scope or wrong-role token gets `401` with a `WWW-Authenticate: Bearer realm="dossier", ...` challenge (with `error`/`error_description` when applicable). The web UI and `/api/*` remain unauthenticated.

Validation is Microsoft.AspNetCore.Authentication.JwtBearer 10.0.16 (with `Microsoft.Bcl.Cryptography` pinned at 10.0.16), using OIDC discovery and JWKS with the metadata `issuer` checked against the configured issuer and at least one asymmetric signing key required. Accepted algorithms are RS256/384/512, PS256/384/512 and ES256/384/512. Discovery and signing keys are cached by the JwtBearer configuration manager and refreshed when a token names an unknown `kid` (rotation). Discovery/JWKS fetch failures, metadata whose `issuer` does not match, or a JWKS with no usable asymmetric keys reject the request (`401`): there is no fail-open path. Tokens and `Authorization` headers are never logged, traced or stored.

Binding stays loopback (`127.0.0.1`, plus `localhost` when it resolves only to bindable loopback addresses) by default. `--bind <IP>` selects another bind address. Binding to any non-loopback address without bearer authentication is refused at startup with a clear error; with auth configured, `/mcp` and the web UI are served on that address. The `Host` header loopback guard applies only to loopback binds. `--bind` accepts an IP address, not a hostname.

## Telemetry

Spans come from the official instrumentation rather than custom Dossier spans:

- `Experimental.ModelContextProtocol` (the MCP SDK): server spans for JSON-RPC methods and `tools/call` (with `gen_ai.tool.name`, `mcp.method.name`, `jsonrpc.request.id` and similar safe attributes).
- `Microsoft.AspNetCore`: inbound HTTP request spans from Kestrel/ASP.NET Core hosting, continuing an incoming W3C `traceparent`/`tracestate`.
- `Dossier` (if any remaining Dossier source emits a span; the custom HTTP/MCP/session spans were removed).

Enable stderr span output with `DOSSIER_TRACE=1` (also `true` or `yes`). The opt-in `ActivityListener` listens to those three source names and writes only allowlisted tag keys to stderr; stdout remains free of anything except protocol messages for `dossier mcp` stdio mode. An authenticated request records only the token's non-secret subject (or `client_id`) on the inbound HTTP span as `enduser.id`.

The SDK and ASP.NET Core spans do not record fact text, query text, tool arguments or results, bearer tokens or `Authorization` headers. A test collects spans from all three sources for HTTP tool calls (including errors) and auth and asserts no span tag or event carries any of that data. If a future SDK tag were added with such data, the stderr writer's tag allowlist keeps it off stderr and the same redaction test covers the in-memory span data.

## Quick smoke

```sh
DOSSIER_DB=./dossier.db dossier serve --port 8787 &
curl -sS -D - -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  --data '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"0"}}}'
curl -sS -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  --data '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
curl -sS -X POST http://127.0.0.1:8787/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  --data '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search","arguments":{"q":"alpha"}}}'
```
