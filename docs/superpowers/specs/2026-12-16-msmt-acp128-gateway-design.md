# MSMT v1.2 ACP-128 Gateway — Design

Date: 2026-12-16
Status: Draft for approval

## Intent

An example .NET 10 solution showing how a back-end server application exchanges ACP-128 military
messages with an external system over MSMT v1.2 (Mercury Secure Message Transport, MITRE ICD v1.2).
The application acts in both MSMT roles at once:

- **MSMT client:** picks queued outbound messages out of its database and sends them to an external
  MSMT server.
- **MSMT server:** listens for inbound MSMT messages and stores them in its database.

It is a reference/example, so clarity and correct protocol use matter more than feature breadth.

## Goals

- A self-contained MSMT protocol library in the solution, created by copying the code of
  https://github.com/blue-heighliner/msmt (MIT) — **not** a reference to the `BlueHeighliner.Msmt`
  NuGet package.
- One gateway app that both sends (from DB) and receives (into DB) over MSMT.
- Running two instances (Node A, Node B) side by side, each with its own SQLite DB, config and
  certificate, demonstrates both directions end to end.
- Transport mode selectable in config: **Message** (one TLS connection per message), **Message with
  rekeying** (Message + `RekeyLimit > 1`) and **Session**. One mode for the whole system: a node's
  listener and sender both use `Gateway:Mode`, and all nodes must be configured alike (the library's
  session listener refuses message-mode clients and vice versa). `RekeyLimit` must also match on
  both sides — the accepting side closes after its own limit.
- Reliable hand-off: an outbound row is only marked `Sent` after the remote application accepts it
  (MSMT application ACK); an inbound message is only ACKed after it is committed to the DB.
- Only configured peers may deliver: each `Gateway:Peers` entry names its expected certificate
  subject; inbound messages from any other identity (even one the CA signed) are Rejected and logged.
- A small HTTP API for queuing and viewing messages during a demo.
- Test certificate generation so the demo works out of the box.

## Non-goals

- Full ACP-128 parsing/validation. Message text is opaque; only a few metadata fields are stored.
- Bundling multiple ACP-128 messages into one MSMT message (the ICD permits it; one ACP-128 message
  = one MSMT message here).
- Production concerns: HA, clustering, DB migrations tooling, authN/authZ on the HTTP API, secret
  stores for keys.
- A UI beyond the HTTP endpoints (Swagger/OpenAPI page is fine).

## Anti-goals

- Depending on the `BlueHeighliner.Msmt` package.
- Silently losing a message: never ACK inbound before the DB commit; never mark outbound `Sent`
  without an Accept.
- Altering the copied library's protocol behaviour (only namespace/assembly renames).

## Constraints

- .NET 10 (`net10.0`); SDK 11 is installed and builds `net10.0`; runtime 10.0.x is installed.
- Library dependencies as in the source repo: `BouncyCastle.Cryptography` 2.6.2,
  `Microsoft.Extensions.DependencyInjection.Abstractions` 10.0.0.
- MIT license notice of the original repo must be kept with the copied code.
- MSMT payload limit: `MsmtLimits.MaxPayloadLength` (16 MiB − 1).
- The library's `RequireFullyQualifiedHostname` defaults to true; the local demo connects to
  `localhost`, so config must be able to turn it off. ICD §5.3.4 requires FQDNs in SNI, so the
  README states the local demo is not ICD-compliant on this point and real deployments must use
  FQDNs with the check enabled.
- The library only supports RSA identity certificates, ≥ 2048-bit keys.
- In the library, a listener accepts only one mode (see Goals), hence one system-wide mode.

## Approaches considered

1. **Generic Host worker + minimal HTTP API (chosen).** ASP.NET Core minimal-API host containing two
   hosted services (outbox sender, inbound listener) plus `POST/GET /messages`. Closest to "a server
   app that sends from a DB and receives into it", and the HTTP API makes a two-node demo easy to
   drive. Picked by the user.
2. Worker service only, messages queued via CLI/seed file. Simpler, but harder to demo interactively.
3. Interactive console app. Easy demo, but does not resemble a server app.

Earlier decisions made by the user:
- Layout: one gateway app, run as two instances (A and B).
- Database: SQLite via EF Core.
- MSMT mode: both message and session modes, selectable in config; one mode for the whole system
  (not dual listeners).
- ACP-128: opaque text plus metadata.
- Reject is final (no retry); receiver DB failure → no answer (retryable on the sender).
- Inbound accepted only from configured peers (expected certificate subject).

## Solution layout

```
c:\dev\msmt\
  Msmt.slnx
  LICENSE-THIRD-PARTY.md            (MIT notice of Blue Heighliner/Msmt)
  README.md                         (how to run the two-node demo)
  src/
    Msmt.Core/                      copied library (namespace Msmt.Core)
    Msmt.Gateway/                   the example gateway app (ASP.NET Core minimal API host)
  tests/
    Msmt.Core.Tests/                copied library tests (namespace Msmt.Core.Tests)
    Msmt.Gateway.Tests/             gateway tests incl. two-node end-to-end test
  tools/
    GenerateCerts.cs                file-based C# app: dev CA + node-a / node-b certs (PEM)
  certs/                            output of GenerateCerts (git-ignored)
  docs/superpowers/specs/           this document
```

### Msmt.Core (copied library)

- Copy `Core/src/**` and `Core/Core.csproj` from the upstream repo (current `main`).
- Rename namespace `BlueHeighliner.Msmt` → `Msmt.Core` (and `.Internal` → `Msmt.Core.Internal`),
  `AssemblyName`/`RootNamespace` → `Msmt.Core`, strip NuGet packaging metadata, update
  `InternalsVisibleTo` to `Msmt.Core.Tests` and keep `DynamicProxyGenAssembly2` (Moq). Keep
  `TreatWarningsAsErrors`; regenerate `packages.lock.json` (don't copy it). No behavioural changes.
- Copy `Docs/ICD.md` (and other `Docs/`) into `src/Msmt.Core/Docs/` for reference.
- Copy `Tests/**` into `tests/Msmt.Core.Tests` with the same rename; they must pass.

### Msmt.Gateway

ASP.NET Core minimal API (`Microsoft.NET.Sdk.Web`), EF Core SQLite.

**Components**

| Component | Responsibility |
|-----------|----------------|
| `GatewayOptions` | Bound from `Gateway` config section (below). |
| `GatewayDbContext` | EF Core context; `EnsureCreated()` at startup (no migrations — example simplicity). |
| `IMsmtTransport` | Gateway-level abstraction with two implementations, chosen by `Gateway:Mode`. `Task<SendResult> SendAsync(PeerEndpoint, byte[] payload, MsmtSendOptions, CancellationToken)`; `StartListening(Func<InboundEnvelope, Task<bool>> onReceive)`. |
| `MessageModeTransport` | Wraps one `IMsmtMessagePeer`. Send = `peer.Request(target, payload, options)`; receive = `peer.Receiver` → hand off to `onReceive` → `responder.Accept()` / `Reject()`. `RekeyLimit` from config (1 = Message mode, >1 = Message with rekeying). |
| `SessionModeTransport` | Wraps one `IMsmtSessionPeer`. Keeps one outgoing `IMsmtConnection` per destination peer, (re)connecting lazily when absent or disconnected (sessions end at their negotiated lifetime). Send = `connection.Request(payload, options)`; receive = `Receiver` on any connection (incoming or outgoing) → `onReceive` → Accept/Reject. |
| `OutboxSender` (BackgroundService) | Polls `OutboundMessages` for `Pending` rows whose `NextAttemptAt <= now`, ordered by precedence then `CreatedAt`; sends each via `IMsmtTransport`; updates status. |
| `InboundStore` | `onReceive` implementation returning `Accepted`, `Rejected` or `Unavailable`. Checks sender identity against `Peers[*].ExpectedSubject` (null/unknown identity → `Rejected`, logged). Otherwise inserts an `InboundMessage` row and commits → `Accepted`. DB failure → `Unavailable`. |
| HTTP endpoints | `POST /messages` (queue outbound), `GET /messages/outbound`, `GET /messages/inbound`, `GET /messages/outbound/{id}`, `POST /messages/outbound/{id}/retry`, `GET /health`. Health: in Message mode, ping each peer with `IMsmtReachabilityChecker.Reach`; in Session mode (where `Reach` is refused by session listeners), report each peer's outgoing connection status instead. OpenAPI document enabled in Development. |

**Answering inbound messages:** `Accepted` → `responder.Accept()`. `Rejected` → `responder.Reject()`
(permanent per ICD NACK semantics). `Unavailable` (temporary DB failure) → no answer: in Session mode
the transport disposes the connection so the sender fails fast; in Message mode the library exposes no
connection to close, so the message is left unanswered and the sender's `ResponseTimeout` ends it.
Either way the sender sees a retryable failure.

Receivers in the library are synchronous delegates; the transport hands work off
(`Task.Run`/channel) and answers the `IMsmtResponder` later, as the library's docs recommend, so the
receiver never blocks on the DB.

**Data model (SQLite)**

`OutboundMessage`
- `Id` (int PK), `Destination` (string — key into `Gateway:Peers`), `Precedence` (enum: Routine,
  Priority, Immediate, Flash, FlashOverride), `Classification` (string, nullable, free text e.g.
  `UNCLAS`), `Originator` (string, nullable), `Dtg` (string, nullable — date-time group as given),
  `Body` (string — the full ACP-128 message text, sent verbatim as UTF-8),
  `Status` (Pending, Sending, Sent, Failed), `Attempts` (int), `NextAttemptAt` (DateTimeOffset),
  `LastError` (string, nullable), `CreatedAt`, `SentAt` (nullable), `AckText` (string, nullable — any
  payload returned with the Accept, decoded as UTF-8).

`InboundMessage`
- `Id` (int PK), `ReceivedAt`, `SenderSubject` (verified certificate subject from MSMT; for session
  mode the connection's remote identity), `RemoteAddress` (string), `Mode` (Message/Session),
  `Body` (string — UTF-8 decoded payload), `BodySha256` (hex, indexed).

**Wire format:** the MSMT payload is exactly the ACP-128 message text in UTF-8 — no envelope, so the
gateway can interoperate with any MSMT peer carrying raw ACP-128. Metadata columns on the outbound side
are not transmitted; they drive local behaviour only (priority/DSCP, filtering). Inbound metadata
columns are therefore limited to what MSMT itself provides (sender identity, address).

**Precedence → MSMT send options** (configurable table; defaults):

| Precedence | `Priority` | `Dscp` |
|------------|-----------:|-------:|
| FlashOverride | 4 | 46 (EF) |
| Flash | 3 | 46 (EF) |
| Immediate | 2 | 34 (AF41) |
| Priority | 1 | 26 (AF31) |
| Routine | 0 | 0 |

**Outbox semantics**
- At-least-once delivery. A row moves `Pending → Sending` (claimed in a DB update), then `Sent` on
  Accept, or back to `Pending` with exponential backoff (`RetryBaseDelay` × 2^attempts, capped at
  `RetryMaxDelay`) on timeout/connection failure, or `Failed` once `MaxAttempts` is reached. A
  received **Reject is final**: the row goes straight to `Failed` (with any reject payload in
  `AckText`), no retries.
  `POST /messages/outbound/{id}/retry` resets a `Failed` row to `Pending`.
- On startup any row left in `Sending` (crash mid-send) is reset to `Pending`.
- Sends to different destinations run concurrently; up to `MaxConcurrentSends` in flight overall.
- Because of at-least-once delivery, the receiver may get duplicates. `InboundStore` deduplicates on
  (`SenderSubject`, `BodySha256`) within `DuplicateWindow` (default 24h): a duplicate is still Accepted
  but not stored again. (ACP-128 messages carry their own DTG/serials, so identical bodies are a
  reliable duplicate signal.)

**Configuration (`appsettings.json`, `Gateway` section; overridable per node)**

```jsonc
{
  "Gateway": {
    "NodeName": "node-a",
    "Mode": "Message",               // Message | Session
    "RekeyLimit": 1,                 // Message mode only; >1 = Message mode with rekeying
    "ListenPort": 5001,              // MSMT listener port
    "RequireFullyQualifiedHostname": false,
    "Certificate": { "CertPem": "../../certs/node-a.pem", "KeyPem": "../../certs/node-a.key", "CaPem": "../../certs/ca.pem" },
    "Database": "Data Source=node-a.db",
    "Peers": {
      "node-b": { "Host": "127.0.0.1", "Port": 5002, "ServerName": "localhost", "ExpectedSubject": "CN=node-b" }
    },
    "Outbox": { "PollInterval": "00:00:02", "MaxAttempts": 10, "RetryBaseDelay": "00:00:05", "RetryMaxDelay": "00:05:00", "MaxConcurrentSends": 4 },
    "Timeouts": { "Handshake": "00:00:30", "Stall": "00:00:30", "Response": "00:02:00" },
    "Session": { "Lifetime": "00:10:00", "MaximumLifetime": "00:10:00" },
    "DuplicateWindow": "1.00:00:00",
    "PrecedenceMap": { /* table above */ }
  },
  "Urls": "http://localhost:6001"
}
```

Ship `appsettings.NodeA.json` and `appsettings.NodeB.json`; run with
`dotnet run --project src/Msmt.Gateway --environment NodeA` (HTTP 6001, MSMT 5001) and `NodeB`
(HTTP 6002, MSMT 5002), each pointing its `Peers` at the other.

### tools/GenerateCerts.cs

File-based app (`dotnet run tools/GenerateCerts.cs`). Uses `System.Security.Cryptography`
`CertificateRequest` (as upstream tests do): RSA 3072 CA (`CN=MSMT Demo CA`), and RSA 3072 leaf certs
(the library requires RSA ≥ 2048) `CN=node-a`, `CN=node-b` with SANs `localhost`, `127.0.0.1`, serverAuth+clientAuth EKUs, 1-year
validity. Writes PEM files to `certs/`. Skips existing files unless `--force`.

### Tests

- `Msmt.Core.Tests`: the copied upstream suite (xUnit, Moq), renamed; must pass unchanged in logic.
- `Msmt.Gateway.Tests` (xUnit):
  - Unit: outbox state transitions/backoff, precedence mapping, inbound dedupe, config validation.
  - End-to-end: two gateway hosts in-process (`WebApplicationFactory` or direct host builders) with
    temp SQLite files and in-memory generated certs, for **each** mode (Message, Message+rekey,
    Session; both nodes configured alike, incl. `RekeyLimit`): queue on A → appears in B's inbound
    and A shows `Sent`; and B → A. Plus: B down → A retries and succeeds once B starts; B's store
    unavailable → A sees a retryable failure and later succeeds; unknown sender identity → Reject →
    A's row `Failed` without retries.

## Left to the builder

- Exact class/file names inside `Msmt.Gateway`, EF configuration details, and endpoint DTO shapes.
- How `SessionModeTransport` serialises reconnects per destination (lock/semaphore).
- Logging (use `ILogger`, structured; log MSMT `Exceptions`/`Disconnected`).
- Whether the e2e tests use `WebApplicationFactory` or plain `IHost`.

## Builder's calls (made during design, open to change)

- Namespace `Msmt.Core` for the copied library (user did not specify).
- `EnsureCreated()` instead of EF migrations.
- Raw ACP-128 text on the wire (no envelope); metadata local only.
- Precedence → Priority/DSCP defaults above.
- Dedupe of inbound duplicates by sender + body hash.
- Single-node dev certs generated by a script; `certs/` git-ignored.
- Session-mode health = outgoing connection status (library ping does not work against session
  listeners).
- `SessionModeTransport` reads sender identity from `IMsmtConnection.Identity`; when null the
  message is treated as from an unknown sender (Rejected).
