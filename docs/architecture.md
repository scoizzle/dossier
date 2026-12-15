# Architecture

Back to the [README](../README.md).

One product project, `src/Dossier/Dossier.csproj`: C# on net10.0, SQLite (WAL) with FTS5, raw ADO.NET, no ORM. Core operations are plain functions over a `DossierStore`, and the CLI, MCP and web layers are thin transports over them. The core has no models and no network. Package dependencies are `Microsoft.Data.Sqlite`, `ModelContextProtocol.AspNetCore` 2.4.1 (the official C# MCP SDK for both stdio and stateless Streamable HTTP), `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.16 for bearer authentication, and `Microsoft.Bcl.Cryptography` 10.0.16 pinned above a vulnerable transitive version; nothing is hand-rolled for the MCP protocol, JWT parsing or signatures. ASP.NET Core Kestrel hosts the web server and `/mcp`. Tests are TUnit on Microsoft.Testing.Platform.

| File | Owns |
| --- | --- |
| `Models.cs` | Request, response and domain types |
| `Store.cs` | `DossierStore`: the SQLite connection, schema and FTS5 index |
| `PostFacts.cs` | Writes: resolution order (declared supersede, hash dedupe, insert), refs, attachments |
| `Dump.cs` | Deterministic ingest, and the markdown heading splitter |
| `Correlate.cs` | The `same_ref` and `shared_tag` matchers |
| `Search.cs` | Search, filters, reverse `ref_target` lookup |
| `Compile.cs` | Ranking, budgeted selection, conflicts, gaps, markdown rendering |
| `Show.cs`, `Retract.cs` | Fact detail with inbound refs; tombstoning |
| `Verify.cs` | Derived status (stale, contested) and the cite check behind `verify` |
| `Changes.cs` | The change journal: paging from a cursor, the subject filter, retention |
| `ContentHash.cs`, `CanonicalJson.cs`, `JsonCodec.cs`, `Names.cs` | Content hashing, canonical JSON, serialization options, name helpers |
| `Mcp.cs` | Shared SDK MCP tool/resource registration, stdio drain-safe transport and in-process test facade |
| `McpAuth.cs` | Opt-in JwtBearer/OIDC bearer-token configuration and validation for `/mcp` |
| `Telemetry.cs` | Opt-in stderr `ActivityListener` covering the MCP SDK, ASP.NET Core and `Dossier` ActivitySources |
| `Web.cs`, `www/index.html`, `www/app.js`, `www/graph.js`, `www/feed.js` | Kestrel HTTP host, Host guard, web UI, `/api/*` SSE events, stateless `/mcp` mount and the embedded page and scripts |
| `Graph.cs` | Bounded graph neighbourhood behind `/api/graph` |
| `Program.cs` | CLI entry point |

## Repository map

```text
README.md          the entry point
docs/              reference docs: concepts, cli, mcp-http, multi-agent, publish, evaluation, install, releasing, architecture
Dossier.sln        solution (src project, tests and the tools demo)
global.json        pins the Microsoft.Testing.Platform test runner
SECURITY.md        security policy: how to report a vulnerability
CONTRIBUTING.md    how to build, test and propose changes
LICENSE            MIT license for Dossier
THIRD-PARTY-NOTICES.md  notices for components shipped in release archives
.github/           CI (ci.yml), the tag-triggered AOT release workflow (release.yml), issue forms and the pull request template
assets/            icon
contract/          JSON Schemas: subject, fact, ref, ops, dossier (the normative shapes)
examples/          memos-bundle/ (committed publish output), NOTICE.md (upstream licenses)
profiles/          consumer quota profiles for publish --profile (copilot-studio.json, generic-large.json)
scripts/           seed.sh, e2e.sh, eval.sh, scaling.sh, scale-test.sh, verify-refs.sh, publish-demo.sh, publish-profile-demo.sh
scripts/smoke-aot.sh       smoke-test a published Native AOT binary
scripts/fleet-eval.mjs     fleet evaluation: several MCP agents on one store, one experiment per failure mode
scripts/seed/      the Memos demo corpus and a notes.md for dump
scripts/eval/      questions.json, sources.json; artifacts/ is git-ignored output
skills/dossier/    SKILL.md: how an agent uses Dossier well (the loop, rules, commands)
src/Dossier/       the reference implementation
tests/Dossier.Tests/  TUnit tests
tools/Dossier.WikipediaDemo/  live demo: post Wikipedia articles as subjects, facts and refs
```
