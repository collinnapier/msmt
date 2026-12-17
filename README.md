# MSMT ACP-128 Gateway (example)

An example .NET 10 solution showing a back-end server exchanging ACP-128 military messages with another system
over **MSMT v1.2** (Mercury Secure Message Transport, MITRE ICD v1.2: TLS 1.3 with a thin message-framing layer).

The gateway plays both MSMT roles at once:

- **MSMT client:** an outbox loop picks queued messages out of its SQLite database and sends them to a peer.
- **MSMT server:** an MSMT listener receives messages from peers and stores them in the same database.

Run two copies (Node A and Node B) and they message each other.

## Layout

| Path | What it is |
|------|------------|
| `src/Msmt.Core/` | MSMT protocol library, copied from [Blue-Heighliner/Msmt](https://github.com/Blue-Heighliner/Msmt) (MIT) and renamed to `Msmt.Core`. See [LICENSE-THIRD-PARTY.md](LICENSE-THIRD-PARTY.md). `Docs/ICD.md` is a transcription of the MSMT ICD v1.2. |
| `src/Msmt.Gateway/` | The example gateway: ASP.NET Core minimal API + background services + EF Core SQLite. |
| `tests/Msmt.Core.Tests/` | The library's own test suite (copied). |
| `tests/Msmt.Gateway.Tests/` | Gateway unit tests and two-node end-to-end tests for every mode. |
| `docs/superpowers/` | Design spec and implementation plan. |

Gateway internals (`src/Msmt.Gateway/`):

| Piece | Role |
|-------|------|
| `Transport/MessageModeTransport.cs` | MSMT message mode (fresh TLS connection per message), or message mode with rekeying when `RekeyLimit > 1`. |
| `Transport/SessionModeTransport.cs` | MSMT session mode: one outgoing session per peer, reopened when it ends. |
| `Outbox/OutboxProcessor.cs` + `OutboxSender.cs` | Sends due `OutboundMessages` rows, records Sent / Failed / retry. |
| `Inbound/InboundStore.cs` | Allow-lists senders, stores the message, then lets the transport acknowledge it. |
| `Api/*.cs` | HTTP endpoints for queuing and viewing messages (a stand-in for "another system writes to the database"). |

## Quick start

Requires the .NET 10 runtime and an SDK that targets `net10.0`.

```sh
# 1. Demo certificates (RSA 3072 CA + node-a / node-b), written to <repo>/certs (git-ignored).
#    An explicit directory argument is relative to src/Msmt.Gateway; add --force to regenerate.
dotnet run --project src/Msmt.Gateway -- generate-certs

# 2. Two terminals
dotnet run --project src/Msmt.Gateway --launch-profile NodeA   # HTTP :6001, MSMT :5001, DB node-a.db
dotnet run --project src/Msmt.Gateway --launch-profile NodeB   # HTTP :6002, MSMT :5002, DB node-b.db
```

Then open the **message console** for each node in a browser:
**http://localhost:6001/** (Node A) and **http://localhost:6002/** (Node B).

- Write a message on the left: choose the peer and precedence (R/P/O/Z/Y), and fill in originator,
  addressee, date-time group, subject and text. The box under the form shows the exact ACP-128 text that
  goes on the wire; choose **Edit raw text** to type it yourself.
- **Send message** queues it. Under **Traffic › Sent** you can watch it go from `Pending` to `Sent`, or to
  `Failed` (with the error and a **Retry** button).
- **Traffic › Received** lists what peers delivered, with the sender's certificate and the full text.
  Both lists refresh every 2 seconds.
- **Check peers** runs the reachability check against each configured peer.

The same actions are available from the HTTP API. To queue a message on Node A for Node B (PowerShell):

```powershell
$body = @{
  destination    = "node-b"
  precedence     = "Immediate"           # Routine | Priority | Immediate | Flash | FlashOverride
  classification = "UNCLAS"
  originator     = "NODE A"
  dtg            = "161200Z DEC 26"
  body           = "ZNR UUUUU`nRR NODEB`nDE NODEA 001 3501200`nZNR UUUUU`nO 161200Z DEC 26`nFM NODE A`nTO NODE B`nBT`nUNCLAS`nSUBJ: TEST`nBT`n#0001`nNNNN"
} | ConvertTo-Json
Invoke-RestMethod http://localhost:6001/messages -Method Post -ContentType application/json -Body $body
```

or with curl:

```sh
curl -X POST http://localhost:6001/messages -H "Content-Type: application/json" \
  -d '{"destination":"node-b","precedence":"Flash","body":"ZNR UUUUU\nRR NODEB\n...\nNNNN"}'
```

Then look at both sides:

```sh
curl http://localhost:6001/messages/outbound     # status Sent once Node B acknowledged it
curl http://localhost:6002/messages/inbound      # the stored message, senderSubject CN=node-a
curl http://localhost:6001/health                # node, mode, MSMT port, peer reachability
```

The OpenAPI document is at `http://localhost:6001/openapi/v1.json`.

### HTTP API

| Endpoint | |
|----------|--|
| `POST /messages` | Queue `{ destination, precedence, classification?, originator?, dtg?, body }`. 400 for an unknown destination, empty body, or body over the MSMT payload limit (16 MiB − 1). |
| `GET /messages/outbound[?status=Pending\|Sending\|Sent\|Failed]` | Newest 100 outbound rows. |
| `GET /messages/outbound/{id}` | One outbound row. |
| `POST /messages/outbound/{id}/retry` | Re-queue a `Failed` row (409 otherwise). |
| `GET /messages/inbound` | Newest 100 received messages. |
| `GET /health` | Node, mode, listener port and per-peer status (contacts each peer). |
| `GET /node` | Node, mode and configured peer names (configuration only, no network calls). |
| `GET /` | The message console page. |

## Modes

One MSMT mode is used by the whole system: a node's listener and sender both use `Gateway:Mode`, and **all
nodes must be configured alike**. The library's session listener refuses message-mode clients and the reverse.

| Mode | Config |
|------|--------|
| Message | `Gateway:Mode=Message`, `Gateway:RekeyLimit=1` (default) |
| Message with rekeying | `Gateway:Mode=Message`, `Gateway:RekeyLimit=5` (any value > 1; **same on both nodes**, the accepting side closes after its own limit) |
| Session | `Gateway:Mode=Session` (`Gateway:Session:Lifetime` / `MaximumLifetime`, default 10 min) |

For example, start both nodes with `--Gateway:Mode=Session` appended to the `dotnet run` command, or with the
environment variable `Gateway__Mode=Session`.

## Delivery semantics

- **The wire payload is the ACP-128 message text in UTF-8, nothing else.** Precedence, classification,
  originator and DTG are stored locally. They are not sent.
- **Precedence sets MSMT queue priority and DSCP marking** (`Gateway:PrecedenceMap`): FlashOverride 4/46,
  Flash 3/46, Immediate 2/34, Priority 1/26, Routine 0/0.
- **At-least-once.** An outbound row is `Sent` only after the receiving application **accepts** it. A receiver
  stores a message before accepting it.
- **A Reject (NACK) is final.** The row becomes `Failed` without retries; `POST .../retry` re-queues it by hand.
- **No answer means retry.** Timeouts, connection failures and a receiver that couldn't write to its database
  all count. The receiver doesn't answer in that last case: in session mode it closes the session; in
  message mode the sender's response timeout fires. The row goes back to `Pending` with exponential backoff
  (`RetryBaseDelay` × 2ⁿ, capped at `RetryMaxDelay`) until `MaxAttempts`.
- **Duplicates.** A retry after a lost acknowledgement can deliver a message twice. The receiver recognises
  an identical body from the same sender within `DuplicateWindow` (24 h) and accepts it without storing it again.
- Rows interrupted mid-send by a crash are re-queued at startup.

## Security notes

- **Only configured peers can deliver messages.** An inbound message is accepted only if the sender's verified
  certificate subject equals some `Gateway:Peers:*:ExpectedSubject`. Any other sender is Rejected and logged,
  even if the CA signed its certificate.
- **The demo is not ICD §5.3.4-compliant on hostnames.** It connects to `localhost` with
  `RequireFullyQualifiedHostname=false`. Real deployments must use fully qualified DNS names in
  `ServerName` and leave the check enabled.
- **Outgoing peer identity.** In session mode the gateway checks that the peer presents `ExpectedSubject`
  before sending. In message mode the library doesn't expose the server's certificate, so the peer is
  identified only by the TLS chain plus the `ServerName` check. Give each node its own hostname in its
  certificate. The demo certificates both carry `localhost`.
- **Demo-only material.** The certificates are for demos and their private keys are unencrypted. The HTTP
  API has no authentication. It binds to `localhost` only and accepts only `localhost`/`127.0.0.1` Host
  headers (`AllowedHosts`). Put authentication (API key, JWT or mTLS) in front of it before exposing it.

## Tests

```sh
dotnet test Msmt.slnx
```

`Msmt.Gateway.Tests` starts real MSMT listeners on free loopback ports and covers message, message-with-rekeying
and session modes end to end.
