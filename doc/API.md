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
| `GET /api/runs/{runId}/messages` | The transcript of a run, `messages.jsonl`, as `application/x-ndjson`; `404` for an unknown id |
| `GET /api/runs/{runId}/events` | The timeline of a run, `events.jsonl`, as `application/x-ndjson`; `404` for an unknown id |
| `POST /api/runs/{runId}/stop` | Stops a run: `200` with the manifest; `409` for a run in a terminal status   |
| `DELETE /api/runs/{runId}` | Removes a run in a terminal status and its output directory: `204`; `409` while it is `waiting` or `playing` |
| `POST /feed/Recovery/v1/recovery-request` | The recovery operation of the feed: `200` once the State of the match is sent; `400`, `401` ([Recovery request](#recovery-request)) |
| `GET /openapi.json` | The description of `openapi/sandbox.yaml` as one self-contained JSON document        |
| `GET /swagger`      | Swagger UI for that description                                                      |

In `GET /openapi.json` the JSON Schemas are inlined and `info.version` is the version of the build.

Every error answers its status code with `{"error":"...","detail":"..."}`, but for the recovery operation, whose
errors have the form the feed gives them.

## Cases

The image carries the case files of [`cases/`](../cases), one `<caseId>.json` per case in the format of
[`schemas/case/case.schema.json`](../schemas/case/case.schema.json), and loads them at start. Inside the image each
case file is compressed with gzip, `<caseId>.json.gz`; the sandbox loads a case set of either form. A file that fails
the schema stops the container. [`CASES.md`](CASES.md) lists the case set, generated from `cases/`.

- The cases at version 2.0.0 are recorded from matches of December 2026. Beside `class`, `sport`, `tags`,
  `terminal`, `duration` and `script` they carry `source`, `contract`, `covers`, `expected`, `exposes` and an
  `initialState`. `source.kind` is `mixed` where a step listed in `source.authoredSteps` changed the recording.
  They are smaller than their recordings: a case leaves out the trading messages the feed sent more than 1 s after
  the last message of another channel, and a case outside the `baseline` class keeps the 10 markets open the longest
  and the markets its steps name. The first and the last trading message of a match, the first on a new `lineType`
  and every message that is not an Update stay. The feed itself sends more trading messages and more markets than a
  case plays; `source.authoredSteps` gives the counts left out.
- The cases at version 1.1.0 (1008 and 1021) are still the former recorded scenarios, converted to
  the case format without re-recording: they carry no `covers`, `expected` or `exposes` yet.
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

After a `connectionRelease` the run waits for the connections its hold closed. When they are not back within
`waitTimeoutSeconds`, the run ends `failed` with `error` `no connection returned`
([Connection hold](#connection-hold)). In a `recoveryWait` it waits for a recovery request. When none is served
within `waitTimeoutSeconds`, the run ends `failed` with `error` `no recovery request`
([Recovery wait](#recovery-wait)).

A script entry that cannot be played, such as a value that does not deserialize into the channel's model or an
unsupported `messageType`, ends the run `failed` with an `error` that names the script index and the cause.

### Playback

Entry `i` is sent at `startedAt + at / acceleration`, in `at` order; entries with the same `at` keep their script
order. A connection made after the clock started receives the state of the run at that moment as its snapshot, then
the messages sent after it ([Connect state](#connect-state)). The time the script clock stood still after a
`connectionRelease` ([Connection hold](#connection-hold)) or in a `recoveryWait` ([Recovery wait](#recovery-wait))
is added to the send time of every later entry.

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
- Timestamps: each channel has one base for all matches of the case, the first item of the channel in script order,
  or the first `initialState` item of the channel when the script never sends on it, and
  `new = startedAt + (recorded - base) / acceleration`. This applies to `timestamp` of time_table, trading and
  scoreboard, `date` of incident, and `startDate` of time_table, which takes the time_table base. A `startDate`
  keeps the form it has in the case file: its whole seconds are moved and rounded to a whole second, and the part
  of a second it was recorded with is added, so one without a fraction of a second is sent without one, as
  `2026-01-31T12:00:00Z`, and one with a fraction keeps it. Two matches with
  the same recorded `startDate` keep one `startDate`, and the times of a channel keep their recorded order across
  matches. For `startDate` that order holds at `acceleration` 1, where every `startDate` of a run moves by the same
  whole number of seconds; at a higher one the whole seconds come closer and the fractions do not, so two values
  whose whole seconds were recorded less than `acceleration` apart may be sent equal or in the other order, less
  than a second apart. The base differs from channel to channel, so the times of two channels do not compare. A scoreboard
  `timer.timeStamp` takes the item's new `timestamp`. `deleted` of a time_table item takes the item's new
  `timestamp`. No other field changes. In an item sent after the script clock stood still
  ([Connection hold](#connection-hold), [Recovery wait](#recovery-wait)), `timestamp` and `date` are later by the time it stood. `startDate` is
  not: it is a planned time, and a match keeps one `startDate` through the run.

### Connect state

A run keeps the state of its matches per channel as it plays: on `time_table`, `trading` and `scoreboard` the latest
State of each match, on `incident` every incident of each match. A connection receives that state as its snapshot.

- Initial state. A case file may carry `initialState`: per match, the State on each channel at offset 0, one item or
  an array of items, in the form the feed carries them. It becomes the state of the run when the script clock starts.
  Each item takes its offset then, once. Its timestamps are rewritten against the base of its channel, so they lie
  before `startedAt` when the script sends on that channel. A connection open at that moment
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
  `acceleration` times faster than real time, and not at all while it stands still after a `connectionRelease` or
  in a `recoveryWait`. A match without a `time_table` State is never left out by its age. Script
  entries are sent as recorded, whatever their age.
- End of the retention. When a `retentionEnd` fires, every match the state holds is from then on treated as one past
  the retention, whatever its `startDate`: listed in the `time_table` snapshot, left out of the other three. Its
  state is kept: script entries of the match are still sent and still change it, and a
  [recovery request](#recovery-request) reads it. A match that enters the state later is not affected, and neither
  is one that every channel unbooked and the script sends again.

Where the public feed documentation leaves the behaviour open, the sandbox does this:

- While a snapshot is being sent to one connection, the runs of that key send nothing; the entries due meanwhile go
  out, in order, once the empty array is sent. The connection receives every message sent after its snapshot and
  none of those the snapshot already holds.
- Heartbeats continue while a snapshot is being sent.
- A connection that does not take its snapshot within 30 seconds is closed.
- A reconnect is a connect: the connection receives a snapshot. Nothing sent while it was away is sent again, an
  `OnSubscriptionsRemove` included.

### Recovery request

`POST /feed/Recovery/v1/recovery-request` is the feed's own operation, at the path, with the header and with the body
of the public feed documentation. The header `ApiKey` carries the key of the run, a GUID as on the hubs. The body
`{"matchId":"..."}` names a match by the id the run sent it with.

| Case                                                                     | Status | Body                                            |
| ------------------------------------------------------------------------ | ------ | ----------------------------------------------- |
| Served                                                                   | `200`  | `{"code":"SUCCESS"}`                            |
| The `ApiKey` header is missing or is not a GUID                          | `401`  | `{"code":"AUTH_INVALID_TOKEN","error":"..."}`   |
| No `matchId`, or a body that is not a JSON object                        | `400`  | `{"code":"MISSING_MATCH_ID","error":"..."}`     |
| `matchId` is empty                                                       | `400`  | `{"code":"EMPTY_MATCH_ID","error":"..."}`       |
| `matchId` is not a UUID in the 8-4-4-4-12 form                           | `400`  | `{"code":"INVALID_UUID","error":"..."}`         |
| No `playing` run of the key holds a State of the match on any channel    | `400`  | `{"code":"UNAVAILABLE_MATCH_ID","error":"..."}` |

- What it sends. To every connection of the key that has its snapshot, the state the run keeps of the match, with
  `msgType` `5` (RecoverySnapshot): the latest State on `time_table`, `trading` and `scoreboard`, and on `incident`
  every incident in one `OnUpdate`, in the order the run keeps them. Each item has the offset and the times it was
  last sent with. A channel whose state holds nothing of the match receives nothing, and so does a hub with no open
  connection. The answer comes after the messages are sent.
- Whatever the retention. A match past the 5 hours, or under a `retentionEnd`, is recovered like any other.
- The state does not change: a match that connect snapshots left out before the request is left out after it.
- The messages never fall inside a connect snapshot being sent to a connection of the key, and they go out while the
  script clock stands still too.
- A body sent with a content type other than JSON is not read: the request is answered as one without `matchId`.
- Not built: the feed's limit of one request per match every 10 seconds, which the feed answers with `429`, and the
  answer `FAILURE`, "Match is not booked". The sandbox serves every request, and answers `UNAVAILABLE_MATCH_ID` for
  a match it holds no State of.

### Fault directives

A script entry with `directive` in place of a message produces a fault the feed itself can produce, on the
connections of the run's `ApiKey` on the hubs its `channels` name. Connections of another key are never touched, and
no directive holds data back, but for these waits: the 250 ms a `connectionDrop` or a `connectionHold` waits before
its abort, in which the run sends nothing to the key, and the time the script clock stands still after a
`connectionRelease` or in a `recoveryWait`. A `retentionEnd` and a `recoveryWait` name no `channels`: they act on
the run as a whole and close no connection.

| `directive`       | Effect                                                                                           |
| ----------------- | ------------------------------------------------------------------------------------------------ |
| `heartbeatStop`   | The named hubs send no `OnHeartbeat` to the connections of the key, from the hub's next 5 second tick. A connection of the key that opens during the silence receives none either, from the tick after it opened. |
| `heartbeatResume` | Ends the silence the same run began on the named hubs. The next heartbeat arrives with the hub's next 5 second tick. |
| `connectionDrop`  | The server closes the connections of the key on the named hubs that have their snapshot. The sandbox reconnects nothing. |
| `connectionHold`  | The server closes the connections of the key on the named hubs and refuses every connect of the key on them ([Connection hold](#connection-hold)). |
| `connectionRelease` | Ends the refusal the same run began on the named hubs. The script clock then stands still until the consumer is back. |
| `retentionEnd`    | The connect snapshot treats every match the run holds at that moment as past the 5-hour retention ([Connect state](#connect-state)). It sends nothing. |
| `recoveryWait`    | The script clock stands still until a recovery request for a match of the run is served ([Recovery wait](#recovery-wait)). |

- When it fires. A directive with `at` fires at `startedAt + at / acceleration`, in script order with the message
  entries. A directive with `after: { "event": "snapshotServed", "batch": n }` waits for a snapshot instead: it fires
  once per run, when the first connection on one of its channels has been sent batch `n` of its snapshot. The empty
  array that ends a snapshot is no batch. A snapshot with fewer than `n` batches does not fire it, so whether it
  fires depends on the `snapshotBatchSize` of the connections.
- `connectionDrop` at `at` closes every connection of the key on the named hubs that has received its snapshot. With
  `after` it closes the one connection whose batch it waited for, right after that batch: the connection receives
  no further batch and no empty array.
- How a connection is closed. As a feed host does when it shuts down, the sandbox aborts the HTTP connection and
  sends no SignalR close message: the connection ends with an error. A client with automatic reconnect reconnects;
  a client without one sees its connection closed with that error. The reconnect is a connect and receives a whole
  snapshot ([Connect state](#connect-state)).
- The abort comes 250 ms after the directive fires, so that the last message sent before it arrives; an abort
  discards what is still on its way, on the feed as here. A connection the client closes in those 250 ms is
  written to the timeline as closed by the server.
- A long-polling connection has no HTTP connection of its own to abort. It receives the SignalR close message with
  `allowReconnect` set and ends with no error; a client with automatic reconnect reconnects.
- A heartbeat the hub is sending at the moment a `heartbeatStop` fires, or a connection opens during a silence,
  can still arrive; the one after it does not.
- A silence ends with its run. A run that completes, fails or is stopped with a `heartbeatStop` not yet resumed
  ends that silence. Where two runs of one key have stopped the heartbeat of a hub, it resumes once each of them
  has resumed it or ended.
- The heartbeat interval is real time; `acceleration` moves only the moment a directive fires.
- A directive that names no known directive or channel, or carries neither or both of `at` and `after`, ends the
  run `failed` with the script index in `error`. So does a `connectionHold` or a `connectionRelease` with `after`:
  the two take `at` only. A `retentionEnd` and a `recoveryWait` take `at` only too, and one with `channels` ends the
  run the same way.

Every directive that fires is listed in `summary.directives` of the manifest, in the order they fired:
`scriptIndex`, `directive`, `channels`, empty for a directive that names none, and `at`, the instant it fired. A directive that did not fire is not listed.

### Connection hold

A `connectionDrop` lets the client reconnect at once, so whether the reconnect comes before or after the entries
that follow the drop depends on the wait of the client and on `acceleration`. A `connectionHold` and its
`connectionRelease` take that out: the entries between the two are played before any reconnect is served.

- The hold. `connectionHold` closes every connection of the key on the named hubs, as a `connectionDrop` at `at`
  does, one that is still taking its snapshot included. From then the sandbox refuses every connect of the key on
  those hubs. Connections of the key on the other hubs, and of other keys, are not touched. A long-polling
  connection may end without the close message a `connectionDrop` leaves it: the poll that would fetch the
  message is a request of the key on a held hub, and is refused.
- One hold per hub. Until a hold is released on every hub it names, no other `connectionHold` of the script names
  one of those hubs: the sandbox does not load a case in which one does.
- The refusal. A refused connect gets no HTTP answer: the sandbox aborts the connection of the request before
  SignalR takes it, the negotiate request and the WebSocket request alike. The client sees a failed connection, as
  from a feed host that is draining, and its retry loop goes on. A refused connect leaves no line in the timeline.
  The sandbox answers with no HTTP status: neither the `503` of a proxy with no server up nor the `429` of a
  connection rate limit.
- The stretch. The run plays on while the hold lasts. Its entries reach no connection of the key on the held hubs
  and leave no transcript line there; the state of the run takes them ([Connect state](#connect-state)).
- The release. `connectionRelease` ends the refusal on the hubs it names. A release that names some of the hubs of
  a hold ends the refusal on those alone, and the run plays on; the hold is released when the last of its hubs is.
  The script clock then stands still until every hub on which the hold closed a connection has a connection of the
  key with its snapshot, all at the same moment. A connection the hold closed does not count, also while its
  close is still under way. That snapshot is a connect snapshot and holds the state of the entries played during
  the hold: a State changed in the stretch arrives as changed, a match unbooked in it is absent.
- After the return. The entries after the release go out later by the time the clock stood, and `timestamp` and
  `date`, as the sandbox rewrites them, move by the same time, so an entry after the release, a RecoverySnapshot
  included, reaches the consumer that came back. A hold that closed no connection waits for none.
- No return. `waitTimeoutSeconds` bounds the wait, in real time, from the instant the release fired. When it
  passes, the run ends `failed` with `error` `no connection returned`.
- An open hold. A hold ends with its run: a run that completes, fails or is stopped with a `connectionHold` not yet
  released ends the refusal and leaves no `connectionReleased` line. Where two runs of one key hold a hub, the
  refusal ends once each of them has released it or ended. The run that releases first waits from its own
  release, so it fails with `no connection returned` when the other holds the hub longer than its
  `waitTimeoutSeconds`.

A test waits on `summary.connectionHolds` of the manifest, which `GET /api/runs/{runId}` gives as it stands and
`run.json` holds from each change on: one entry per hold, in the order they fired. The summary of a run that has
fired no hold has no `connectionHolds`.

| Key           | Holds                                                                                     |
| ------------- | ----------------------------------------------------------------------------------------- |
| `scriptIndex` | The script index of the `connectionHold`                                                  |
| `channels`    | The hubs it names                                                                         |
| `heldAt`      | The instant it fired                                                                      |
| `releasedAt`  | The instant the last of its hubs was released; `null` while one is held                   |
| `returnedAt`  | The instant the script clock ran again after the release; `null` until then               |

A consumer without automatic reconnect connects again once `releasedAt` is set. A connect made earlier is refused,
and so is one made while another run of the key still holds the hub.

### Recovery wait

A `recoveryWait` makes the run wait for the consumer to ask for a match, so that a case can show that the recovery
request brings back what the connect snapshot no longer carries.

- The wait. When the directive fires, the script clock stands still until a [recovery request](#recovery-request)
  for a match of the run has been served. The messages of the request are sent and on the run output before the wait
  is over, so a `recoveryWait` may be the last entry of a script.
- One request each. Every `recoveryWait` takes one served request. A request served before the directive fired, and
  taken by no earlier `recoveryWait`, counts: the clock then does not stand still.
- After the wait. The later entries go out later by the time the clock stood, and `timestamp` and `date` move with
  them, as after a connection hold.
- No request. `waitTimeoutSeconds` bounds the wait, in real time, from the instant the directive fired. When it
  passes, the run ends `failed` with `error` `no recovery request`.

`summary.recoveryWaits` of the manifest lists the waits in the order they fired. The summary of a run that has fired
none has no `recoveryWaits`. A test asks for a match of an entry whose `requestedAt` is `null`.

| Key           | Holds                                                                                     |
| ------------- | ----------------------------------------------------------------------------------------- |
| `scriptIndex` | The script index of the `recoveryWait`                                                    |
| `matchIds`    | The ids, as sent, of the matches the state of the run held when it fired, in the order they entered the state |
| `waitingAt`   | The instant it fired                                                                      |
| `requestedAt` | The instant of the request it took, before `waitingAt` for an earlier one; `null` until its messages are sent |

## Run output

A run leaves three files in `/output/runs/<runId>/` of the container, in the formats of
[`schemas/run-output/v1/`](../schemas/run-output/v1). Each run operation returns the bytes of its file.

| File             | Operation                        | Holds                                                                        |
| ---------------- | -------------------------------- | ---------------------------------------------------------------------------- |
| `run.json`       | `GET /api/runs/{runId}`          | The manifest: the run, its case, its status and the `summary`                |
| `messages.jsonl` | `GET /api/runs/{runId}/messages` | The transcript: one line per message as sent to one connection, in send order |
| `events.jsonl`   | `GET /api/runs/{runId}/events`   | The timeline: the run, its connections, the snapshots and the directives     |

- A live run can be read. While a run is `waiting` or `playing`, a stream operation returns the whole lines written
  so far and ends; the full transcript and timeline are read after a terminal status. `run.json` is written when
  the run is created and rewritten at every status change. Between two status changes `GET /api/runs/{runId}`
  returns the `summary` as of the request, and the file holds the `summary` as of the last status change. After a
  terminal status nothing is written to the three files. A `run.json` another process holds open on a file system
  that then refuses its replacement keeps its earlier content until the next status change; do not hold it open.
- Keeping the files. Mount a directory at `/output`: `docker run -p 51858:51858 -v "$PWD/output:/output" <image>`.
  The sandbox runs as a non-root user. On Linux, run it as the owner of the mounted directory:
  `--user "$(id -u):$(id -g)"`. A run whose output cannot be written ends `failed` with `error`
  `the run output cannot be written: ...`, at creation when its directory cannot be made.
- `DELETE /api/runs/{runId}` removes the directory of the run. Nothing else removes one: without a mount the files
  live as long as the container. A file another process holds open on a file system that then refuses its removal
  is left on the mount: the run is removed all the same, with `204`, and the container log names what is left.
- A run never takes a `runId` a directory under `/output/runs/` already has, so a mount kept across containers
  keeps the runs of each.
- No client identity. The output holds no address, no header and no user agent of a client. A connection is named
  by its SignalR connection id, and a run by the `apiKey` it was started with.
- Outside the image the directory is `Output:Directory` of the configuration, `output` under the working directory
  when it is not set.

### Transcript

`messages.jsonl` holds one line per item of an `OnUpdate`, per connection it was sent to: an `OnUpdate` of two items
sent to three connections of its hub is six lines.

- `seq` counts the lines from 1 without a gap. `at` is the instant the send returned.
- `connectionId` names the receiving connection, as its `connected` line of the timeline does. The receivers of a
  message are the connections bound to the run when its send began; a connection has no line after its
  `disconnected`.
- `payload` is the item in its JSON form, as rewritten for the run ([Playback](#playback)), whatever hub protocol
  the connection speaks. `matchId`, `msgType` and `offset` repeat what the payload carries.
- `scriptIndex` is the zero-based position of the script entry the item came from. An item of a connect snapshot
  or of a recovery request carries the index of the entry whose state it reflects. An item of the case's `initialState` carries `null`.
- A system event, an `OnSubscriptionsRemove`, a heartbeat and the empty array that ends a snapshot are no feed
  message and leave no line.
- A message sent while no connection of the key is open on its hub leaves no line.

### Timeline

`events.jsonl` holds one line per event, `seq` from 1 without a gap.

| `kind`             | Written when                                                              | Carries                                          |
| ------------------ | ------------------------------------------------------------------------- | ------------------------------------------------ |
| `runStarted`       | The script clock starts                                                   |                                                  |
| `runCompleted`, `runStopped`, `runFailed` | The run reaches its terminal status; the last line | |
| `connected`        | A hub connection presenting the key takes part in the run                 | `connectionId`, `channel`, `protocol`, `snapshotBatchSize`, `offset` |
| `disconnected`     | A connection the timeline names closes before the run ends                | `connectionId`, `by`                             |
| `snapshotServed`   | A connection was sent a snapshot                                          | `connectionId`, `snapshot`, `batches`, `messages` |
| `directiveFired`   | A fault directive fires                                                   | `directive`, `scriptIndex`, `channels`           |
| `heartbeatStopped`, `heartbeatResumed` | A `heartbeatStop` or `heartbeatResume` fires; the line after its `directiveFired` | `channels`, `scriptIndex` |
| `connectionHeld`, `connectionReleased` | A `connectionHold` or `connectionRelease` fires; the line after its `directiveFired` | `channels`, `scriptIndex` |
| `retentionEnded`, `recoveryWaiting` | A `retentionEnd` or `recoveryWait` fires; the line after its `directiveFired` | `scriptIndex` |
| `recoveryRequested` | A recovery request for a match of the run is served; the lines of its snapshots follow | `matchId` |

- `connected`. `protocol` is `json` or `messagepack`. `snapshotBatchSize` is the size the connection named, `null`
  when it named none. `offset` is `null`: the sandbox reads no offset from a connection. A connection opened while
  the run plays is written when its snapshot begins. A connection already open when the run starts is written when
  the run first plays to it, with the instant of the line as `at`. A reconnect is a connection of its own.
- `disconnected`. `by` is `server` for a connection the sandbox closed: by a `connectionDrop` or a
  `connectionHold`, or because it did not take its connect snapshot in time. It is `shutdown` for one closed while the container stops, else `client`.
  A connection that closes after the run ended leaves no line.
- `snapshotServed` with `ConnectionSnapshot` is written once per connection, after the empty array that ends its
  connect snapshot: `batches` and `messages` count the non-empty events and the items of this run in it, both `0`
  for a run that holds no state on that hub. A snapshot a `connectionDrop` cut leaves no line. A script entry
  whose items carry `msgType` `2`, `3` or `5` is a snapshot the script sends: one line per connection it was sent
  to, with `ConnectionSnapshot`, `BookingSnapshot` or `RecoverySnapshot`, `batches` `1` and its item count. A
  message of a [recovery request](#recovery-request) leaves the same line, with `RecoverySnapshot`.
- A silence still open when its run ends is ended with the run ([Fault directives](#fault-directives)) and leaves
  no `heartbeatResumed`.
- `rateLimited` is part of the schema and is never written: the sandbox limits no connection attempts.

### Summary

`summary` of the manifest is counted from the transcript and the timeline.

| Figure                     | Counts                                                                               |
| -------------------------- | ------------------------------------------------------------------------------------ |
| `connections`              | The `connected` lines: one consumer on four hubs counts 4, a reconnect counts again  |
| `messages.<channel>`       | The transcript lines of the channel, `sent`, and per `msgType`, `byMsgType`           |
| `offsets.<channel>`        | `first` and `last`, the lowest and the highest offset of the channel's lines; `resent`, the sends that repeated an offset the run had already sent on the channel |
| `snapshots`                | The `snapshotServed` lines by kind: `connection`, `recovery`, `booking`               |
| `directives`               | The directives fired ([Fault directives](#fault-directives))                          |
| `connectionHolds`          | The holds fired, each with its release and return ([Connection hold](#connection-hold)); absent when none fired |
| `recoveryWaits`            | The recovery waits fired ([Recovery wait](#recovery-wait)); absent when none fired    |
| `matches`                  | One entry per match the run played, whether or not a connection received it           |

- A channel without a transcript line has no entry in `messages` and `offsets`. A send to several connections
  counts once in `resent`.
- `matches[].finalState` is the last `time_table` status of the match by its name in the feed: `Undefined`,
  `Not Started`, `Started`, `Finished`, `Suspended` or `Canceled`. Any other code is given as its number, and a
  match without a `time_table` message is `Undefined`.
- `matches[].marketsByStatus` counts the markets of the match's trading message of the highest offset. The feed
  gives a market no status of its own, so a market counts as `Opened` when one of its outcomes is Opened, else as
  `Resulted` when one is Resulted, else as `Removed` when one is Removed, else as `Undefined`. `Opened`, `Removed`
  and `Resulted` are always present, `Undefined` only when it is not `0`.
- `matches[].incidentsByType` counts the incidents of the match by `type`, each `index` once as last sent.
- A run started with `start: now` that no connection joins ends `completed` with `connections` `0`, an empty
  transcript and the `matches` it played.

## Version

The git tag, the Docker image tag, `info.version` of the served description and `sandboxVersion` of
`GET /api/version` carry one version string. A tag build takes it from the tag: `v3.0.0-rc.1` gives `3.0.0-rc.1`.
Any other build reports `3.0.0-dev`.
