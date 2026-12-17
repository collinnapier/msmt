# MSMT ACP-128 Gateway Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A .NET 10 solution with a copied MSMT v1.2 library and an example gateway app that sends ACP-128 messages from a SQLite outbox over MSMT and stores MSMT-received messages in SQLite.

**Architecture:** `Msmt.Core` is the upstream Blue Heighliner library copied and renamed. `Msmt.Gateway` is an ASP.NET Core minimal-API host with an `IMsmtTransport` (message-mode or session-mode implementation chosen by config), an `OutboxProcessor` driven by a `BackgroundService`, and an `InboundStore` that decides Accept/Reject/no-answer. Two instances (NodeA/NodeB) talk to each other.

**Tech Stack:** .NET 10 (`net10.0`, C# 14), BouncyCastle.Cryptography 2.6.2, EF Core SQLite 10.x, xUnit 2.9.x, Moq, Microsoft.Extensions.TimeProvider.Testing.

**Spec:** `docs/superpowers/specs/2026-12-16-msmt-acp128-gateway-design.md`

Upstream source (cloned): `C:/Users/Collin/AppData/Local/Temp/claude/5907c2667f103edd/afaade03-4ea0-4924-9ed3-718273490d84/scratchpad/repo/msmt` (referred to below as `$UP`).

## Global Constraints

- Target `net10.0`; `Nullable` enable, `ImplicitUsings` enable, `TreatWarningsAsErrors` true in every project.
- Never reference the `BlueHeighliner.Msmt` NuGet package.
- Library namespace `BlueHeighliner.Msmt` → `Msmt.Core`; `BlueHeighliner.Msmt.Internal` → `Msmt.Core.Internal`; tests → `Msmt.Core.Tests`. No behavioural changes to library code.
- Keep upstream MIT notice: `LICENSE-THIRD-PARTY.md` at root, and the copied library directory carries `LICENSE`.
- One MSMT mode per system: `Gateway:Mode` = `Message` | `Session` drives both listener and sender. `RekeyLimit` must be equal on both nodes.
- Wire payload = ACP-128 body text as UTF-8 bytes, nothing else.
- Precedence → (Priority, Dscp): FlashOverride (4, 46), Flash (3, 46), Immediate (2, 34), Priority (1, 26), Routine (0, 0).
- Received Reject is final → `Failed`, no retry. Receiver DB failure → no answer (session: dispose connection; message: leave unanswered).
- Inbound accepted only when sender identity subject equals some `Peers[*].ExpectedSubject` (ordinal, case-insensitive); otherwise Reject.
- Duplicate inbound (same `SenderSubject` + `BodySha256` within `DuplicateWindow`, default 24h) → Accept, don't store again.
- Certificates: RSA 3072, CA `CN=MSMT Demo CA`, leaves `CN=node-a`/`CN=node-b`, SANs `localhost` + `127.0.0.1`, EKU serverAuth+clientAuth, 1-year validity. Library requires RSA ≥ 2048.
- Demo uses `ServerName: "localhost"` with `RequireFullyQualifiedHostname: false`; README must state this is not ICD §5.3.4-compliant.
- Ports: NodeA HTTP 6001 / MSMT 5001; NodeB HTTP 6002 / MSMT 5002.

## Review Focus

1. `POST /messages` with unknown destination, empty body, or a body over `MsmtLimits.MaxPayloadLength` bytes → 400, nothing queued (Task 7 test).
2. Process killed mid-send leaves rows `Sending` → reset to `Pending` on startup, not stuck forever (Task 5 test).
3. Peer offline when a message is queued → row stays `Pending` with backoff and is delivered once the peer comes up (Task 7 e2e test).
4. Session lifetime expires between sends → next send reconnects transparently (Task 6 test with 2 s lifetime).
5. Inbound payload that is not valid UTF-8 → stored (lossy decode), hash over raw bytes, Accepted, no crash (Task 4 test).

---

## File Structure

```
Msmt.slnx
.gitignore                      (bin/ obj/ certs/ *.db *.db-shm *.db-wal)
LICENSE-THIRD-PARTY.md
README.md
src/Msmt.Core/                  Msmt.Core.csproj, LICENSE, Docs/*.md, src/** (copied)
src/Msmt.Gateway/
  Msmt.Gateway.csproj           Sdk.Web; refs Msmt.Core, EF Core Sqlite, OpenApi
  Program.cs                    `generate-certs` command or GatewayApp.Create(args).Run()
  GatewayApp.cs                 builds the WebApplication (services, endpoints)
  Configuration/GatewayOptions.cs   options classes + validation
  Configuration/Precedence.cs       enum + PrecedenceMap
  Data/GatewayDbContext.cs, Data/OutboundMessage.cs, Data/InboundMessage.cs
  Certificates/DevCertificateGenerator.cs
  Transport/IMsmtTransport.cs   interface + SendResult/InboundEnvelope/InboundDisposition
  Transport/MsmtTransportFactory.cs  credentials + mode switch
  Transport/MessageModeTransport.cs, Transport/SessionModeTransport.cs
  Inbound/InboundStore.cs
  Outbox/OutboxProcessor.cs, Outbox/OutboxSender.cs
  Api/MessageEndpoints.cs, Api/HealthEndpoints.cs
  appsettings.json, appsettings.NodeA.json, appsettings.NodeB.json
tests/Msmt.Core.Tests/          copied upstream tests
tests/Msmt.Gateway.Tests/
  TestCerts.cs                  wraps DevCertificateGenerator into a temp dir (shared fixture)
  TestNodes.cs                  builds two GatewayApp instances on free ports
  *Tests.cs per task
```

Deviation from spec (builder's call): the cert generator is `dotnet run --project src/Msmt.Gateway -- generate-certs <dir>` instead of a separate `tools/GenerateCerts.cs`, so tests and the tool share one `DevCertificateGenerator`.

---

### Task 1: Solution scaffold + copied library + copied tests

**Files:**
- Create: `Msmt.slnx`, `.gitignore`, `LICENSE-THIRD-PARTY.md`, `src/Msmt.Core/**`, `tests/Msmt.Core.Tests/**`

**Interfaces:**
- Produces: project `src/Msmt.Core/Msmt.Core.csproj`, assembly/namespace `Msmt.Core` exposing the upstream public API (`IMsmtMessagePeer`, `IMsmtSessionPeer`, `IMsmtConnection`, `MsmtCredentials`, `MsmtNameTarget`, `MsmtSendOptions`, `MsmtResponse`, `IMsmtResponder`, `MsmtIdentity`, `MsmtLimits`, `IMsmtReachabilityChecker`, `MsmtReachabilityChecker`, `MsmtOptions`, `MsmtMessagePeerOptions`, `MsmtSessionPeerOptions`).

- [ ] **Step 1:** `git init` in `c:\dev\msmt`; write `.gitignore` (dotnet standard + `certs/`, `*.db*`).
- [ ] **Step 2:** Copy `$UP/Core/src` → `src/Msmt.Core/src`, `$UP/Core/Core.csproj` → `src/Msmt.Core/Msmt.Core.csproj`, `$UP/Docs` → `src/Msmt.Core/Docs`, `$UP/LICENSE` → `src/Msmt.Core/LICENSE`, `$UP/.editorconfig` → root. Copy `$UP/Tests/src`, `Tests.csproj`, `coverage.runsettings` → `tests/Msmt.Core.Tests/` (csproj renamed `Msmt.Core.Tests.csproj`). Do not copy `packages.lock.json`.
- [ ] **Step 3:** Rename with a scratchpad script (Node/Python, run against the copied dirs): `BlueHeighliner.Msmt` → `Msmt.Core` in all `.cs`/`.csproj`. In `Msmt.Core.csproj`: `RootNamespace`/`AssemblyName` = `Msmt.Core`, delete the packaging `PropertyGroup` and the README `None` item. `AssemblyInfo.cs`: `InternalsVisibleTo("Msmt.Core.Tests")` + keep `DynamicProxyGenAssembly2`. Test csproj: `RootNamespace`/`AssemblyName` = `Msmt.Core.Tests`, ProjectReference `..\..\src\Msmt.Core\Msmt.Core.csproj`.
- [ ] **Step 4:** Write `LICENSE-THIRD-PARTY.md` naming the source repo URL, the copied paths, and the full MIT text with "Copyright (c) 2026 Blue Heighliner". Create `Msmt.slnx` with both projects (`dotnet new sln --format slnx` + `dotnet sln add`).
- [ ] **Step 5:** Verify: `grep -r BlueHeighliner src tests` → only in comments/LICENSE text (none in code). `dotnet build Msmt.slnx` → 0 warnings, 0 errors. `dotnet test tests/Msmt.Core.Tests` → all pass (same count as upstream).
- [ ] **Step 6:** Commit `chore: add solution with Msmt.Core copied from Blue-Heighliner/Msmt`.

### Task 2: Gateway project, options, data model, dev certificates

**Files:**
- Create: `src/Msmt.Gateway/Msmt.Gateway.csproj`, `Configuration/GatewayOptions.cs`, `Configuration/Precedence.cs`, `Data/*.cs`, `Certificates/DevCertificateGenerator.cs`, `Program.cs` (cert command only for now)
- Create: `tests/Msmt.Gateway.Tests/Msmt.Gateway.Tests.csproj`, `TestCerts.cs`, `PrecedenceMapTests.cs`, `GatewayOptionsTests.cs`, `DevCertificateGeneratorTests.cs`

**Interfaces:**
- Produces:
  - `enum TransportMode { Message, Session }`
  - `enum Precedence { Routine, Priority, Immediate, Flash, FlashOverride }`
  - `sealed class PrecedenceMapping { int Priority; int Dscp; }`; `GatewayOptions.PrecedenceMap : Dictionary<Precedence, PrecedenceMapping>` defaulting to the Global Constraints table; `MsmtSendOptions GatewayOptions.SendOptionsFor(Precedence p)`.
  - `sealed class GatewayOptions` (section `"Gateway"`): `string NodeName`, `TransportMode Mode`, `int RekeyLimit = 1`, `int ListenPort`, `bool RequireFullyQualifiedHostname = true`, `CertificateOptions Certificate {CertPem, KeyPem, CaPem}`, `string Database`, `Dictionary<string, PeerOptions> Peers` with `PeerOptions {string Host; int Port; string ServerName; string ExpectedSubject}`, `OutboxOptions Outbox {TimeSpan PollInterval=2s; int MaxAttempts=10; TimeSpan RetryBaseDelay=5s; TimeSpan RetryMaxDelay=5min; int MaxConcurrentSends=4}`, `TimeoutOptions Timeouts {Handshake=30s; Stall=30s; Response=2min}`, `SessionOptions Session {Lifetime=10min; MaximumLifetime=10min}`, `TimeSpan DuplicateWindow = 24h`; `IEnumerable<string> Validate()` returning error messages (RekeyLimit ≥ 1, ports 0–65535, every peer has Host/ServerName/ExpectedSubject, MaxAttempts ≥ 1, MaxConcurrentSends ≥ 1).
  - `enum OutboundStatus { Pending, Sending, Sent, Failed }`; entities `OutboundMessage` / `InboundMessage` with exactly the spec's columns (`InboundMessage.Mode` is `TransportMode`); `GatewayDbContext(DbContextOptions<GatewayDbContext>)` with `DbSet<OutboundMessage> OutboundMessages`, `DbSet<InboundMessage> InboundMessages`, indexes on `(Status, NextAttemptAt)` and `(SenderSubject, BodySha256)`. Enums stored as strings. `DateTimeOffset` stored via value converter to UTC ticks (`long`) so SQLite can order/compare.
  - `static class DevCertificateGenerator { static void Generate(string directory, IEnumerable<string> nodeNames, bool force); }` writing `ca.pem`, `ca.key`, `<node>.pem`, `<node>.key` (PKCS#8 PEM).

- [ ] **Step 1: Tests.** `PrecedenceMapTests.SendOptionsFor_UsesDefaultTable` — theory over the 5 rows asserting `Priority` and `Dscp`. `GatewayOptionsTests.Validate_ReportsMissingExpectedSubject`, `Validate_ReportsRekeyLimitBelowOne`, `Validate_DefaultsAreValidWithOnePeer`. `DevCertificateGeneratorTests.Generate_ProducesCertsTheLibraryAccepts`: generate into temp dir for `node-a`, then `MsmtCredentials.FromPemFiles(node-a.pem, node-a.key, ca.pem)` succeeds, identity subject == `CN=node-a`, RSA key size 3072, SAN contains `localhost` and `127.0.0.1`; second call with `force:false` leaves file timestamps unchanged.
- [ ] **Step 2:** `dotnet test tests/Msmt.Gateway.Tests` → FAIL (types missing).
- [ ] **Step 3:** Implement the types above. Generator follows `$UP/Tests/src/TestMsmtCertificates.cs` (`CertificateRequest`, `RSA.Create(3072)`, SHA-256, PKCS1). `Program.cs`: if `args[0] == "generate-certs"` → `DevCertificateGenerator.Generate(args.ElementAtOrDefault(1) ?? "certs", ["node-a","node-b"], args.Contains("--force"))` and exit 0. `TestCerts` = xUnit collection fixture generating once into a temp dir, exposing `string Dir` and `string PathOf(string file)`.
- [ ] **Step 4:** Tests pass.
- [ ] **Step 5:** Commit `feat(gateway): options, data model, dev certificate generator`.

### Task 3: Transport contract

**Files:**
- Create: `Transport/IMsmtTransport.cs`, `Transport/MsmtTransportFactory.cs`

**Interfaces:**
- Produces:
  ```csharp
  public enum SendOutcome { Accepted, Rejected, Failed }   // Failed = retryable
  public sealed record SendResult(SendOutcome Outcome, string? ResponseText = null, string? Error = null);
  public enum InboundDisposition { Accepted, Rejected, Unavailable }
  public sealed record InboundEnvelope(string? SenderSubject, string RemoteAddress, TransportMode Mode, byte[] Payload);
  public delegate Task<InboundDisposition> InboundHandler(InboundEnvelope envelope, CancellationToken ct);
  public interface IMsmtTransport : IAsyncDisposable
  {
      void Start(InboundHandler handler);                 // starts the MSMT listener on ListenPort
      int? ListeningPort { get; }                          // actual port after Start
      Task<SendResult> SendAsync(string peerName, byte[] payload, MsmtSendOptions options, CancellationToken ct);
      Task<IReadOnlyDictionary<string, string>> GetPeerHealthAsync(CancellationToken ct); // peer → "reachable"/"unreachable"/"connected"/"disconnected"
  }
  public static class MsmtTransportFactory
  {
      public static MsmtCredentials LoadCredentials(GatewayOptions o); // FromPemFiles(Cert, Key, Ca), paths relative to AppContext.BaseDirectory's content root are resolved by caller
      public static IMsmtTransport Create(GatewayOptions o, ILoggerFactory lf); // Mode switch
  }
  ```
- Both transports map options: `HandshakeTimeout/StallTimeout/ResponseTimeout` from `Timeouts`, `RequireFullyQualifiedHostname`, message: `RekeyLimit`; session: `SessionLifetime = Session.Lifetime`, `MaximumSessionLifetime = Session.MaximumLifetime`.
- Shared rules for both transports:
  - `SendAsync`: unknown peerName → `ArgumentException`. `MsmtResponse.Success` true → `Accepted` (ResponseText = UTF-8 of payload), false → `Rejected`. Any exception (Timeout, socket, InvalidOperation, connection closed) → `Failed` with `Error = ex.Message`. Always dispose `MsmtResponse.Payload`.
  - Receiver: copy payload to `byte[]`, dispose owner immediately, then `_ = Task.Run(...)` calling the handler and answering. Handler exceptions count as `Unavailable`. If `responder` is null (sender used Send), still call handler, nothing to answer.
  - Subscribe `peer.Exceptions` to `ILogger.LogWarning`.

- [ ] **Step 1:** Write the contract file and factory (factory throws `NotSupportedException` until Task 6 adds implementations — use stubs that compile). Build passes. No tests for a pure contract; coverage comes in Tasks 4–6.
- [ ] **Step 2:** Commit `feat(gateway): transport contract`.

### Task 4: InboundStore

**Files:**
- Create: `Inbound/InboundStore.cs`; Test: `tests/Msmt.Gateway.Tests/InboundStoreTests.cs`

**Interfaces:**
- Consumes: `GatewayDbContext`, `GatewayOptions`, `InboundEnvelope`, `InboundDisposition`.
- Produces: `sealed class InboundStore(IDbContextFactory<GatewayDbContext> db, IOptions<GatewayOptions> options, TimeProvider time, ILogger<InboundStore> log)` with `Task<InboundDisposition> HandleAsync(InboundEnvelope e, CancellationToken ct)` (signature matches `InboundHandler`).

Tests use a real SQLite file in a temp dir (`EnsureCreated`), options with peer `node-b` / `ExpectedSubject = "CN=node-b"`, `FakeTimeProvider`.

- [ ] **Step 1: Tests.**
  - `KnownSender_IsStoredAndAccepted`: envelope from `CN=node-b`, body `"ZNR UUUUU\nRR ABC\nDE XYZ 001 3501200\n..."` → `Accepted`; one row, `Body` equal, `BodySha256` = lowercase hex SHA-256 of payload, `ReceivedAt` = fake now, `Mode`/`RemoteAddress` copied.
  - `SubjectMatch_IsCaseInsensitive`: `cn=NODE-B` → `Accepted`.
  - `UnknownSender_IsRejectedAndNotStored`: `CN=intruder` → `Rejected`, 0 rows.
  - `NullSender_IsRejected`.
  - `Duplicate_WithinWindow_AcceptedButNotStoredTwice`: same envelope twice → both `Accepted`, 1 row.
  - `Duplicate_AfterWindow_StoredAgain`: advance fake time 25 h → 2 rows.
  - `InvalidUtf8_IsStoredLossily`: payload `[0xFF, 0xFE, 0x41]` → `Accepted`, row stored, hash over raw bytes.
  - `DatabaseFailure_ReturnsUnavailable`: `IDbContextFactory` mock that throws → `Unavailable`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement. Order: identity check → hash → dedupe query (`ReceivedAt >= now - DuplicateWindow`) → insert → `SaveChangesAsync`. Catch DB exceptions → log error, `Unavailable`. Log rejects at Warning with subject.
- [ ] **Step 4:** Tests pass.
- [ ] **Step 5:** Commit `feat(gateway): inbound store with sender allow-list and dedupe`.

### Task 5: OutboxProcessor

**Files:**
- Create: `Outbox/OutboxProcessor.cs`, `Outbox/OutboxSender.cs`; Test: `tests/Msmt.Gateway.Tests/OutboxProcessorTests.cs`

**Interfaces:**
- Consumes: `IMsmtTransport.SendAsync`, `GatewayOptions.SendOptionsFor`, `GatewayDbContext`.
- Produces:
  - `sealed class OutboxProcessor(IDbContextFactory<GatewayDbContext> db, IMsmtTransport transport, IOptions<GatewayOptions> options, TimeProvider time, ILogger<OutboxProcessor> log)`
    - `Task<int> ResetInFlightAsync(CancellationToken ct)` — `Sending` → `Pending`; returns count.
    - `Task<int> ProcessDueAsync(CancellationToken ct)` — claims up to `MaxConcurrentSends` rows with `Status == Pending && NextAttemptAt <= now`, ordered by `Precedence` desc then `CreatedAt`; sets `Sending` and saves; sends concurrently (`Task.WhenAll`); records results; returns number processed.
    - `static TimeSpan Backoff(int attempts, TimeSpan baseDelay, TimeSpan max)` = `min(baseDelay × 2^(attempts−1), max)` (attempts ≥ 1).
  - `sealed class OutboxSender(OutboxProcessor p, IOptions<GatewayOptions> o, ILogger<OutboxSender> log) : BackgroundService` — `ResetInFlightAsync` once, then loop `ProcessDueAsync`; if it returned 0, wait `PollInterval` (via `TimeProvider`-aware `Task.Delay`). Exceptions in a cycle are logged, loop continues.
- Result handling: each send increments `Attempts`. `Accepted` → `Sent`, `SentAt = now`, `AckText`. `Rejected` → `Failed`, `AckText`, `LastError = "Rejected by peer"`. `Failed` → if `Attempts >= MaxAttempts` → `Failed`, else `Pending`, `NextAttemptAt = now + Backoff(Attempts, ...)`; `LastError = result.Error`.

Tests: SQLite temp DB, `Mock<IMsmtTransport>`, `FakeTimeProvider`, `RetryBaseDelay=5s`, `RetryMaxDelay=5min`, `MaxAttempts=3`, `MaxConcurrentSends=2`.

- [ ] **Step 1: Tests.**
  - `Accepted_MarksSent`: row → `Sent`, `Attempts==1`, `SentAt==now`, `AckText=="ok"`; transport called with payload `Encoding.UTF8.GetBytes(Body)` and `options.Priority==3, Dscp==46` for a Flash row.
  - `Rejected_IsFinal`: → `Failed`, `Attempts==1`; a second `ProcessDueAsync` after advancing 1 h does not call transport again.
  - `TransientFailure_BacksOff`: → `Pending`, `NextAttemptAt == now+5s`, `LastError` set; second `ProcessDueAsync` without advancing time → 0 processed; after advancing 5 s → retried.
  - `Backoff_DoublesAndCaps`: `Backoff(1)=5s`, `Backoff(2)=10s`, `Backoff(4)=40s`, `Backoff(20)=5min`.
  - `MaxAttempts_ReachedMarksFailed`: 3 transient failures → `Failed`.
  - `ProcessDue_RespectsPrecedenceAndBatchSize`: 3 due rows (Routine old, Flash new, Immediate) → first call sends Flash & Immediate only (returns 2).
  - `ResetInFlight_ResetsSendingRows` (Review Focus 2).
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Tests pass.
- [ ] **Step 5:** Commit `feat(gateway): outbox processor with backoff and final rejects`.

### Task 6: Message and Session transports

**Files:**
- Create: `Transport/MessageModeTransport.cs`, `Transport/SessionModeTransport.cs`; Modify: `Transport/MsmtTransportFactory.cs`
- Test: `tests/Msmt.Gateway.Tests/TransportTests.cs`

**Interfaces:**
- Consumes: Task 3 contract, `Msmt.Core` peers.
- Produces: `sealed class MessageModeTransport(GatewayOptions o, MsmtCredentials c, ILogger log) : IMsmtTransport`; `sealed class SessionModeTransport(GatewayOptions o, MsmtCredentials c, ILogger log) : IMsmtTransport`; factory returns the one matching `Mode`.

Mode-specific behaviour:
- **Message:** `IMsmtMessagePeer` (`RekeyLimit`, `MaxIdleTime` default). Send = `peer.Request(new MsmtNameTarget{Host,Port,ServerName}, payload, options, ct)`. Receiver identity = `identity.Subject`, remote = `source.Host:source.Port`. `Unavailable` → do nothing (leave unanswered). Health = `MsmtReachabilityChecker.Reach` per peer (bounded by Handshake timeout) → "reachable"/"unreachable".
- **Session:** `IMsmtSessionPeer`. One outgoing connection per peer in a `ConcurrentDictionary<string, IMsmtConnection>`, guarded by a per-peer `SemaphoreSlim`: reuse if `Status == Connected`, else dispose old, `Connect`, `await Wait(ct)`; `Wait` false → `SendResult(Failed, Error: "connect failed")`. Send = `connection.Request(payload, options, ct)`. Receiver identity = `connection.Identity?.Subject`, remote = `connection.Remote`. `Unavailable` → `connection.Dispose()`. Health = per peer "connected" if a held connection is `Connected`, else "disconnected". `DisposeAsync` disposes connections then peer.

Tests: two transports in-process on ports from a free-port helper (bind `TcpListener` on 0, read port, stop), certs from `TestCerts`, `ServerName="localhost"`, `RequireFullyQualifiedHostname=false`, `Timeouts.Response=3s`. Theory over `(Message, 1)`, `(Message, 5)`, `(Session, 1)` where needed.

- [ ] **Step 1: Tests.**
  - `Send_AcceptedByPeer` (theory, all modes): B handler returns `Accepted` and records envelope → A gets `Accepted`; B's envelope `SenderSubject == "CN=node-a"`, payload bytes equal, `Mode` correct.
  - `Send_BothDirections` (Session): A→B and B→A both `Accepted`.
  - `Send_RejectedByPeer` (all modes): handler `Rejected` → `Rejected`.
  - `Send_Unavailable_IsRetryableFailure` (all modes): handler `Unavailable` → `Failed` (message mode within Response timeout ≈3 s; session mode quickly).
  - `Send_PeerDown_Fails` (all modes): no B started → `Failed`.
  - `Session_ReconnectsAfterLifetime` (Review Focus 4): `Session.Lifetime=MaximumLifetime=2s`; send, wait 3 s, send again → both `Accepted`.
  - `Health_ReportsPeers`: message mode → `{"node-b":"reachable"}`; session after one send → `"connected"`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement both transports and the factory switch.
- [ ] **Step 4:** Tests pass (run 3× to check for flakiness).
- [ ] **Step 5:** Commit `feat(gateway): message and session MSMT transports`.

### Task 7: Host wiring, HTTP API, node configs, end-to-end

**Files:**
- Create: `GatewayApp.cs`, `Api/MessageEndpoints.cs`, `Api/HealthEndpoints.cs`, `appsettings.json`, `appsettings.NodeA.json`, `appsettings.NodeB.json`, `Properties/launchSettings.json` (profiles NodeA/NodeB); Modify: `Program.cs`
- Test: `tests/Msmt.Gateway.Tests/TestNodes.cs`, `ApiTests.cs`, `EndToEndTests.cs`

**Interfaces:**
- Consumes: everything above.
- Produces: `static class GatewayApp { static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null); }` — binds/validates `GatewayOptions` (fail startup listing `Validate()` errors), resolves cert paths relative to `ContentRootPath`, registers `AddDbContextFactory<GatewayDbContext>(UseSqlite)`, `TimeProvider.System`, singleton `IMsmtTransport` via factory, `InboundStore`, `OutboxProcessor`, hosted `OutboxSender`, plus a hosted service that runs `EnsureCreated` and `transport.Start(inboundStore.HandleAsync)` on start; `AddOpenApi()` + `MapOpenApi()` in Development.
- Endpoints (JSON, camelCase, enums as strings):
  - `POST /messages` body `{ destination, precedence, classification?, originator?, dtg?, body }` → 201 + `Location: /messages/outbound/{id}` + row. 400 (`ValidationProblem`) when destination not in `Peers`, body null/whitespace, or `UTF8.GetByteCount(body) > MsmtLimits.MaxPayloadLength`. New rows: `Pending`, `Attempts=0`, `NextAttemptAt=CreatedAt=now`.
  - `GET /messages/outbound?status=` and `GET /messages/inbound` → newest first, max 100.
  - `GET /messages/outbound/{id}` → 200 / 404.
  - `POST /messages/outbound/{id}/retry` → 404 unknown; 409 unless `Failed`; else reset to `Pending`, `Attempts=0`, `NextAttemptAt=now` → 200.
  - `GET /health` → `{ node, mode, listening: port, peers: {...} }`.
- Node configs per spec section "Configuration": NodeA (`node-a`, HTTP 6001, MSMT 5001, peer `node-b` 127.0.0.1:5002 `CN=node-b`, DB `Data Source=node-a.db`, certs `../../certs/...`), NodeB mirrored. `Mode: "Message"`, `RekeyLimit: 1` in base `appsettings.json`.

`TestNodes`: builds A and B with `GatewayApp.Create([], b => { b.WebHost.UseUrls("http://127.0.0.1:0"); b.Configuration.AddInMemoryCollection(...) })` using free MSMT ports, temp DB files, `TestCerts` paths, `Outbox.PollInterval=200ms`, `RetryBaseDelay=500ms`, `Timeouts.Response=3s`; exposes `HttpClient A, B`; `StartB()` separately to allow the peer-down test.

- [ ] **Step 1: Tests.**
  - `ApiTests.Post_InvalidRequests_Return400` (Review Focus 1): unknown destination, empty body, body of `MaxPayloadLength + 1` ASCII chars → 400 and `GET /messages/outbound` empty.
  - `ApiTests.Retry_OnlyForFailed`: 409 for `Pending`, 404 for unknown id.
  - `EndToEndTests.Delivers_AtoB_and_BtoA` (theory: `Message/1`, `Message/5`, `Session/1`): POST to A for `node-b` and to B for `node-a`; poll (≤15 s) until A's row `Sent` and B's inbound contains the body with `senderSubject == "CN=node-a"`; and vice versa.
  - `EndToEndTests.PeerOffline_DeliveredWhenItStarts` (Review Focus 3): start A only, POST, observe `Pending` with `attempts ≥ 1`; start B → row reaches `Sent`.
  - `EndToEndTests.UnknownSender_FailsWithoutRetry`: B's peer entry for `node-a` has `ExpectedSubject = "CN=someone-else"` → A's row `Failed`, `attempts == 1`, `lastError == "Rejected by peer"`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement `GatewayApp`, endpoints, configs, `Program.cs` (`generate-certs` branch else `GatewayApp.Create(args).Run()`).
- [ ] **Step 4:** `dotnet test Msmt.slnx` → all pass (run e2e 3× for flakiness).
- [ ] **Step 5:** Commit `feat(gateway): host, HTTP API and end-to-end tests`.

### Task 8: README + manual demo

**Files:** Create: `README.md`

- [ ] **Step 1:** README: what it is; project layout; attribution to Blue-Heighliner/Msmt (MIT) and pointer to `LICENSE-THIRD-PARTY.md` + `src/Msmt.Core/Docs/ICD.md`; quick start: `dotnet run --project src/Msmt.Gateway -- generate-certs certs`, then two terminals `dotnet run --project src/Msmt.Gateway --launch-profile NodeA` / `NodeB`; sample `curl`/PowerShell `Invoke-RestMethod` POST with an example ACP-128 body; switching modes (`Gateway__Mode=Session`, `Gateway__RekeyLimit=5` — must match on both nodes); delivery semantics (at-least-once, Reject final, dedupe); security notes (allow-list, `RequireFullyQualifiedHostname=false` demo-only, not ICD §5.3.4-compliant, demo private keys unencrypted).
- [ ] **Step 2:** Manual demo: generate certs, run NodeA and NodeB, POST A→B and B→A, confirm rows via GET and `/health`. Repeat with `Gateway__Mode=Session`.
- [ ] **Step 3:** Commit `docs: README with two-node demo`.
