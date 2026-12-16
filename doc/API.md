# API docs

This section describes what the sandbox server serves. By default it listens on port `51858`
([Running Applications](RUNNING_APPS.md)).

## Feed hubs

The server serves four SignalR hubs: `/time_table`, `/trading`, `/scoreboard` and `/incident`. Each hub is also
served under `/v1/...`, for example `/v1/trading`. The hubs support the JSON and MessagePack protocols.

Query parameters:

| Parameter           | Description                                                                          |
| ------------------- | ------------------------------------------------------------------------------------ |
| `ApiKey`            | Any non-empty GUID. A missing or invalid value closes the connection. The value binds the connection to the runs started with it. |
| `snapshotBatchSize` | The largest number of messages one `OnUpdate` event of the connection's snapshot carries. Missing, `0` or not a whole number from `1` up: the snapshot comes in one event. |

On connect the server sends the connection its snapshot: the state of the playing runs of its `ApiKey` on the hub's
channel, as `OnUpdate` events with `msgType` `2`, then `OnUpdate` with an empty array, which ends the snapshot
([Connect state](#connect-state)). It sends `OnHeartbeat` every 5 seconds, unless a directive of a run of the
connection's key has stopped it ([Fault directives](#fault-directives)). A connection whose `ApiKey` matches no
playing run receives the empty array and the heartbeats and nothing else; the feed data of a case reaches the
connections of a run's key ([Runs](#runs)).

The feed messages and their data contracts are described in the public feed documentation at
<https://docs.beter.co>.

## REST API

The REST API is described in [`openapi/sandbox.yaml`](../openapi/sandbox.yaml).

| Operation           | Response                                                                             |
| ------------------- | ------------------------------------------------------------------------------------ |
| `GET /api/version`  | `{"sandboxVersion": "...", "outputVersion": 1, "contract": null}`                    |
| `GET /api/health`   | `{"status":"ok"}` once the case set is loaded; `503` with an error body until then   |
| `GET /api/cases`    | The catalogue rows; `?tag=` (repeatable, all must match), `?status=active\|retired\|all` |
| `GET /api/cases/{caseId}` | The case file with `status`; `404` for an unknown id                           |
| `POST /api/cases`   | Loads a case for the container's life: `201` with its row, or `422` with the schema errors |
| `POST /api/runs`    | Starts a run of one case: `201` with the run manifest; `400`, `404`, or `410` for a retired case |
| `GET /api/runs`     | The manifests of every run the container holds, oldest first; `?status=` filters, `400` for an unknown status |
| `GET /api/runs/{runId}` | The manifest of a run; `404` for an unknown id                                   |
| `POST /api/runs/{runId}/stop` | Stops a run: `200` with the manifest; `409` for a run in a terminal status   |
| `DELETE /api/runs/{runId}` | Removes a run in a terminal status: `204`; `409` while it is `waiting` or `playing` |
| `GET /openapi.json` | The description of `openapi/sandbox.yaml` as one self-contained JSON document        |
| `GET /swagger`      | Swagger UI for that description                                                      |

In `GET /openapi.json` the JSON Schemas are inlined and `info.version` is the version of the build.

`GET /api/runs/{runId}/messages` and `GET /api/runs/{runId}/events` are mapped but not built yet. They answer `501`
with `{"error":"not_implemented","detail":"..."}`. Every other error answers its status code with
`{"error":"...","detail":"..."}`.

## Cases

The image carries the case files of [`cases/`](../cases), one `<caseId>.json` per case in the format of
[`schemas/case/case.schema.json`](../schemas/case/case.schema.json), and loads them at start. A file that fails the
schema stops the container.

- The case files are the former recorded scenarios, converted to the case format without re-recording: they carry
  `class`, `sport`, `tags`, `terminal`, `duration` and `script`, and no `covers`, `expected` or `exposes` yet.
- [`cases/retired.json`](../cases/retired.json) lists the retired ids, each with its `date` and `replacedBy` (an id
  or `null`). A retired id is listed with `?status=retired` or `?status=all` and resolves on
  `GET /api/cases/{caseId}` with `status: retired` and `replacedBy`. It carries the case file only while `cases/`
  keeps one.
- `POST /api/cases` takes a case file without `caseId`, or with one from `100000` up. The case is held in memory
  only: it is never written to disk and is gone after a restart.
- A run plays a case ([Runs](#runs)).

## Runs

A run plays one case to every hub connection that presents the run's `apiKey` as the feed `ApiKey`.

- `POST /api/runs` takes `caseId`, `apiKey`, and optionally `acceleration` (default `1`), `start` (default the case's
  `start`, else `onConnect`) and `waitTimeoutSeconds` (default `60`). Any other property is refused with `400`.
- `apiKey` is a non-empty GUID, as the hubs require of the feed `ApiKey`, in the hyphenated 8-4-4-4-12 form, in any
  letter case. Any other form, braces or 32 digits without hyphens included, is refused with `400`. Keys are compared
  as GUIDs, so a hub connection presenting the same GUID in another letter case is bound to the run; the manifest
  gives the key in lowercase.
- `acceleration` is from `0.25` to the case's `maxAcceleration`, `20` for a case that names none. It scales the
  script clock only: the heartbeat interval and `waitTimeoutSeconds` are real time.
- Several runs under one key play at the same time, each on its own clock, as distinct matches.
- The end, stop or deletion of a run closes no connection. An open connection receives the next run of its key.

### Status

A run is `waiting`, then `playing`, then one of `completed`, `stopped` and `failed`.

| Status      | Meaning                                                                    |
| ----------- | -------------------------------------------------------------------------- |
| `waiting`   | The script clock has not started.                                          |
| `playing`   | The script clock runs.                                                     |
| `completed` | The last script entry was sent.                                            |
| `stopped`   | `POST /api/runs/{runId}/stop` stopped the run, or the container shut down. |
| `failed`    | The sandbox could not play the case; `error` says why.                     |

With `start: onConnect` the script clock starts when a connection presenting the key is open on any of the four hubs:
at creation when one already is, else at the first such connect. When none joins within `waitTimeoutSeconds`, the run
ends `failed` with `error` `no connection joined`. With `start: now` the clock starts at creation, and the run plays
to its end with or without a connection.

A script entry that cannot be played, such as a value that does not deserialize into the channel's model or an
unsupported `messageType`, ends the run `failed` with an `error` that names the script index and the cause.

### Playback

Entry `i` is sent at `startedAt + at / acceleration`, in `at` order; entries with the same `at` keep their script
order. A connection made after the clock started receives the state of the run at that moment as its snapshot, then
the messages sent after it ([Connect state](#connect-state)).

| `messageType`                                     | Sent as                                                         |
| ------------------------------------------------- | --------------------------------------------------------------- |
| `time_table`, `trading`, `scoreboard`, `incident` | `OnUpdate` on the hub of the entry's `channel`                  |
| `system_event`                                    | `OnSystemEvent` on the hub of the entry's `channel`             |
| `subscriptions_removed`                           | `OnSubscriptionsRemove` with the `ids` of the entry's value, on the hub of its `channel` |

A directive entry sends nothing; it produces a fault ([Fault directives](#fault-directives)).

Each run rewrites the recorded content:

- Match ids: every recorded match id gets one new GUID for the run, the same on the four channels. This covers the
  `id` of every item and every id of `subscriptions_removed`. Two runs never share an id.
- Offsets: one counter for the container, starting at `1` and shared by every run. An item with `msgType` `1`
  (update) takes the next number. An item with any other `msgType` takes no new number when it can repeat one: the
  number an earlier item of the match on that channel took under the same recorded offset, which is the same State
  sent again and may be lower than the last number; else the last number of the match on that channel; else the next
  number. `system_event` and `subscriptions_removed` carry no offset.
- Timestamps: for each match and channel, the first item in script order is the base, and
  `new = startedAt + (recorded - base) / acceleration`. This applies to `timestamp` of time_table, trading and
  scoreboard, `date` of incident, and `startDate` of time_table, which takes the time_table base of its match. A
  scoreboard `timer.timeStamp` takes the item's new `timestamp`. No other field changes.

### Connect state

A run keeps the state of its matches per channel as it plays: on `time_table`, `trading` and `scoreboard` the latest
State of each match, on `incident` every incident of each match. A connection receives that state as its snapshot.

- Initial state. A case file may carry `initialState`: per match, the State on each channel at offset 0, one item or
  an array of items, in the form the feed carries them. It becomes the state of the run when the script clock starts.
  Each item takes its offset then, once. Its timestamps are rewritten against the same base as the script's, so they
  lie before `startedAt` when the script sends the match on that channel later. A connection open at that moment
  receives the items as `msgType` `3` (BookingSnapshot); a connection that starts an `onConnect` run by connecting
  receives them as its snapshot.
- Snapshot. On connect, a connection receives every item of the state of its channel with `msgType` `2`
  (ConnectionSnapshot) and the offset the item was last sent with; serving a snapshot takes no number from the
  counter, so the same State has the same offset on every connection. The items come in `OnUpdate` events of at
  most `snapshotBatchSize` items, none empty, in no promised order, and an `OnUpdate` with an empty array ends the
  snapshot. The snapshot covers the runs of the key that are `playing`; a run that has ended contributes nothing.
- Scripted snapshots. A script item with `msgType` `3` (BookingSnapshot) or `5` (RecoverySnapshot) is sent as
  recorded, to the connections open at that moment. The state takes it, unless its offset is lower than the one
  the state holds: a RecoverySnapshot of an older State changes nothing. A connection made later receives the State
  with `msgType` `2`.
- Unbooking. `subscriptions_removed` takes the named matches out of the state of its channel.
- Retention. A match whose `startDate`, as rewritten, lies more than 5 hours back on the script clock is listed in
  the `time_table` snapshot and left out of the snapshots of the other three channels. The script clock runs
  `acceleration` times faster than real time. A match without a `time_table` State is never left out. Script
  entries are sent as recorded, whatever their age.

Where the public feed documentation leaves the behaviour open, the sandbox does this:

- While a snapshot is being sent to one connection, the runs of that key send nothing; the entries due meanwhile go
  out, in order, once the empty array is sent. The connection receives every message sent after its snapshot and
  none of those the snapshot already holds.
- Heartbeats continue while a snapshot is being sent.
- A connection that does not take its snapshot within 30 seconds is closed.
- A reconnect is a connect: the connection receives a snapshot. Nothing sent while it was away is sent again, an
  `OnSubscriptionsRemove` included.

### Fault directives

A script entry with `directive` in place of a message produces a fault the feed itself can produce, on the
connections of the run's `ApiKey` on the hubs its `channels` name. Connections of another key are never touched, and
no directive holds data back.

| `directive`       | Effect                                                                                           |
| ----------------- | ------------------------------------------------------------------------------------------------ |
| `heartbeatStop`   | The named hubs send no `OnHeartbeat` to the connections of the key, from the hub's next 5 second tick. A connection of the key that opens during the silence receives none either, from the tick after it opened. |
| `heartbeatResume` | Ends the silence the same run began on the named hubs. The next heartbeat arrives with the hub's next 5 second tick. |
| `connectionDrop`  | The server closes the connections of the key on the named hubs that have their snapshot. The sandbox reconnects nothing. |

- When it fires. A directive with `at` fires at `startedAt + at / acceleration`, in script order with the message
  entries. A directive with `after: { "event": "snapshotServed", "batch": n }` waits for a snapshot instead: it fires
  once per run, when the first connection on one of its channels has been sent batch `n` of its snapshot. The empty
  array that ends a snapshot is no batch. A snapshot with fewer than `n` batches does not fire it, so whether it
  fires depends on the `snapshotBatchSize` of the connections.
- `connectionDrop` at `at` closes every connection of the key on the named hubs that has received its snapshot. With
  `after` it closes the one connection whose batch it waited for, right after that batch: the connection receives
  no further batch and no empty array.
- How a connection is closed. The client receives the SignalR close message with `allowReconnect` set, the one a
  feed host sends when it shuts down, and the connection ends. A client with automatic reconnect reconnects; a
  client without one sees its connection closed with no error. The reconnect is a connect and receives a whole
  snapshot ([Connect state](#connect-state)).
- A heartbeat the hub is sending at the moment a `heartbeatStop` fires, or a connection opens during a silence,
  can still arrive; the one after it does not.
- A silence ends with its run. A run that completes, fails or is stopped with a `heartbeatStop` not yet resumed
  ends that silence. Where two runs of one key have stopped the heartbeat of a hub, it resumes once each of them
  has resumed it or ended.
- The heartbeat interval is real time; `acceleration` moves only the moment a directive fires.
- A directive that names no known directive or channel, or carries neither or both of `at` and `after`, ends the
  run `failed` with the script index in `error`.

Every directive that fires is listed in `summary.directives` of the manifest, in the order they fired:
`scriptIndex`, `directive`, `channels` and `at`, the instant it fired. A directive that did not fire is not listed.

### Manifest

The run operations return the run manifest of
[`schemas/run-output/v1/run.schema.json`](../schemas/run-output/v1/run.schema.json). Its `summary` carries the
directives fired so far ([Fault directives](#fault-directives)); its other figures are empty, and the two stream
operations answer `501`, until the run output is built.

## Version

The git tag, the Docker image tag, `info.version` of the served description and `sandboxVersion` of
`GET /api/version` carry one version string. A tag build takes it from the tag: `v3.0.0-rc.1` gives `3.0.0-rc.1`.
Any other build reports `3.0.0-dev`.
