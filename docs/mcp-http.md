# MCP over Streamable HTTP

`dossier serve` runs on ASP.NET Core Kestrel (`WebApplication.CreateSlimBuilder`, Native AOT) and mounts the same MCP server that `dossier mcp` serves over stdio at `/mcp`. Both transports are registered once on the official C# MCP SDK (`ModelContextProtocol` / `ModelContextProtocol.AspNetCore` 2.4.1): one shared set of tools, resources, descriptions and input schemas. The HTTP endpoint uses SDK **stateless** Streamable HTTP (`HttpServerSessionMode.Stateless`): there are no MCP sessions, no `Mcp-Session-Id` header, no event store, no replay buffer and no `GET`/`DELETE` session lifecycle. Any request can go to any replica.

Back to the [README](../README.md). The stdio surface and the rest of the CLI are in [cli](cli.md).

## Endpoints

| Request | What it does |
| --- | --- |
| `POST /mcp` | Accepts one JSON-RPC request or notification. Requires `Content-Type: application/json` (`415` otherwise) and an `Accept` header that allows both `application/json` and `text/event-stream` (`406` otherwise; send `Accept: application/json, text/event-stream`). Responses are Streamable HTTP SSE frames (`text/event-stream`, `event: message`, one `data: <json>` line); a notification (no `id`) gets `202 Accepted` with an empty body. |
| `GET /mcp`, `DELETE /mcp`, other verbs | Not part of the stateless transport; `405 Method Not Allowed` with `Allow: POST`. |

Stateless rules:

- Protocol versions accepted by the SDK: `2024-11-05`, `2025-03-26`, `2025-06-18`, `2025-11-25` and `2026-07-28`. The four handshake revisions accept `initialize` and echo the requested version; an `initialize` asking for an unsupported version succeeds with `2025-11-25` (the latest version this SDK supports for the initialize handshake) as the MCP spec requires, not an error. `2026-07-28` removed the `initialize` handshake and uses the handshake-free per-request metadata path (`server/discover`, `_meta.io.modelcontextprotocol/protocolVersion` and `io.modelcontextprotocol/clientCapabilities`, plus the standard `Mcp-Method`/`Mcp-Name` headers); it does not create server state and no session header is returned. Server capabilities advertise `tools`, `resources` and `logging` (the SDK's default logging capability).
- `tools/list`, `tools/call`, `resources/list`, `resources/templates/list` and `resources/read` work on independent requests with no session header and no prior `initialize` on the same connection.
- Malformed JSON gets a JSON-RPC error response (`-32600` from the SDK's HTTP handler); unsupported methods, unknown tools and invalid parameters return normal JSON-RPC errors. Tool-level failures (`fact_not_found`, invalid arguments, and so on) are returned inside a successful `tools/call` result with `isError: true`.
- Each request builds its own stateless MCP session on the shared server registration, so concurrent requests are independent. `clientInfo.name` provenance applies while a session exists (stdio); a later stateless HTTP request has no initialize memory and uses the authenticated bearer-token actor when auth is configured (see below), else `DOSSIER_AGENT` / `mcp-client`.

## Bearer-token authentication

Authentication is opt-in. It is **caller authentication for audit and access control of the endpoint, not per-user authorization of facts**: the store stays org-wide and a valid token does not narrow what `search` or `compile_dossier` can read. Dossier is a resource server only; it is not an OAuth authorization server, has no dynamic client registration and does not issue tokens.

Configure it with CLI flags or environment variables on `dossier serve`:

| Flag | Environment variable | Meaning |
| --- | --- | --- |
| `--issuer <url>` | `DOSSIER_MCP_ISSUER` | OIDC issuer URL. Discovery is fetched from `<issuer>/.well-known/openid-configuration`. Must be `https` unless it is a loopback URL (for local tests). |
| `--audience <value>` | `DOSSIER_MCP_AUDIENCE` | Required `aud` claim. |
| `--required-scope <scope>` | `DOSSIER_MCP_REQUIRED_SCOPE` | Optional. The token must carry this scope in `scope` (space-separated string) or `scp`. |
| `--required-role <role>` | `DOSSIER_MCP_REQUIRED_ROLE` | Optional. The token must carry this role in `role` or `roles`. |

Auth is enabled as soon as any of those settings is present (flags override environment variables). Both issuer and audience are then required; a partial or invalid configuration refuses to start rather than falling back to unauthenticated mode. When auth is configured **every route requires a valid bearer token**: `/mcp`, the web UI at `/`, its scripts, every `/api/*` endpoint and the `/api/events` stream. It fails closed on the whole pipeline rather than per path, so `serve --bind 0.0.0.0` with auth cannot expose the store through `/api/search` or the UI without a token. Any missing, malformed, expired, wrong-issuer, wrong-audience, wrong-signature, wrong-scope or wrong-role token gets `401` with a `WWW-Authenticate: Bearer realm="dossier", ...` challenge (with `error`/`error_description` when applicable). The web UI therefore also needs a token when auth is on; a browser or script can send `Authorization: Bearer <token>` through a proxy or client that supports headers.

Validation is Microsoft.AspNetCore.Authentication.JwtBearer 10.0.16 (with `Microsoft.Bcl.Cryptography` pinned at 10.0.16), using OIDC discovery and JWKS with the metadata `issuer` checked against the configured issuer and at least one asymmetric signing key required. Accepted algorithms are RS256/384/512, PS256/384/512 and ES256/384/512. Discovery and signing keys are cached by the JwtBearer configuration manager and refreshed when a token names an unknown `kid` (rotation). Discovery/JWKS fetch failures, metadata whose `issuer` does not match, or a JWKS with no usable asymmetric keys reject the request (`401`): there is no fail-open path. Tokens and `Authorization` headers are never logged, traced or stored.

When auth is configured, an MCP write over HTTP records the authenticated caller as the fact's provenance actor instead of `DOSSIER_AGENT` / `mcp-client`: the actor is the first usable claim among `azp`, `appid`, `client_id` and `sub` (in that order) from that request's validated principal, passed through the same sanitizer as `clientInfo.name` (characters outside `[A-Za-z0-9 ._:@/ -]` become `-`, runs collapse, trimmed and capped at 64 characters). Each request resolves its actor from its own principal, so concurrent requests with different tokens never share an actor. If no claim is usable the `DOSSIER_AGENT` / `mcp-client` fallback still applies; stdio continues to use `clientInfo.name`. Only the actor is stored in provenance and, on authenticated requests, recorded on the inbound HTTP span as `enduser.id` (exactly the same resolved, sanitized actor, or omitted when no claim is usable); the raw token, other claims and the `Authorization` header are never recorded there, in spans or in logs.

Binding stays loopback (`127.0.0.1`, plus `localhost` when it resolves only to bindable loopback addresses) by default. `--bind <IP>` selects another bind address. Binding to any non-loopback address without bearer authentication is refused at startup with a clear error; with auth configured, `/mcp` and the web UI are served on that address. `serve` serves plaintext HTTP only, including on a non-loopback bind, so never expose it directly off the loopback interface: terminate TLS in front of it (for example a reverse proxy) and keep the bind address on a private network. The `Host` header loopback guard applies only to loopback binds. `--bind` accepts an IP address, not a hostname.

## Telemetry

Spans come from the official instrumentation rather than custom Dossier spans:

- `Experimental.ModelContextProtocol` (the MCP SDK): server spans for JSON-RPC methods and `tools/call` (with `gen_ai.tool.name`, `mcp.method.name`, `jsonrpc.request.id` and similar safe attributes).
- `Microsoft.AspNetCore`: inbound HTTP request spans from Kestrel/ASP.NET Core hosting, continuing an incoming W3C `traceparent`/`tracestate`.
- `Dossier` (if any remaining Dossier source emits a span; the custom HTTP/MCP/session spans were removed).

Enable stderr span output with `DOSSIER_TRACE=1` (also `true` or `yes`). The opt-in `ActivityListener` listens to those three source names and writes only allowlisted tag keys to stderr; stdout remains free of anything except protocol messages for `dossier mcp` stdio mode. An authenticated request records the same resolved, sanitized provenance actor (see above) on the inbound HTTP span as `enduser.id`; raw claim values are never recorded, and the tag is omitted when no claim is usable. Tag values are escaped so control characters cannot break a stderr line.

Dossier's MCP tool error messages never echo argument values, fact text, query text or subject names: tool failures return a generic static message per error code (and successful results never set a span status description). In addition, an always-on redaction `ActivityListener` registered before the opt-in stderr listener scrubs every activity from the `Dossier`, `Experimental.ModelContextProtocol` and `Microsoft.AspNetCore` sources: it clears `Activity.StatusDescription`, removes any `mcp.resource.uri` tag, and shortens a `resources/read` display name (which the SDK builds from the resource URI) to `resources/read`. This applies to spans delivered to any in-process listener, not only the stderr writer. Tests collect spans from all three sources for HTTP tool calls (including an `isError` call with a secret argument and a `resources/read` of a secret subject), auth and telemetry, and assert no span display name, status description, tag or event carries fact text, query text, tool arguments/results, subject names, bearer tokens or `Authorization` headers.

Residual: the redaction listener is registered from `DossierTelemetry`'s static constructor (and at `serve`/`mcp` startup) before any request, so in the `dossier` binary it runs before any listener Dossier itself creates. A listener that is added in-process *before* Dossier's redaction listener—only possible when embedding Dossier as a library in another host that registers its own `ActivityListener` earlier—can still observe the raw SDK `mcp.resource.uri` tag or resource-specific display name on a `resources/read` span before the scrub runs; `StatusDescription` never carries fact/argument text because tool results are already generic. If a future SDK tag were added with such data, the stderr writer's tag allowlist still keeps it off stderr, while that earlier third-party listener would need Dossier's scrub listener to be registered first.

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
