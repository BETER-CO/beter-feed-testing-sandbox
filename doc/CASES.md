# Case catalogue

This file is generated from `cases/` and `cases/retired.json`; do not edit it by hand.
Regenerate it from the repository root with `dotnet run --project src/Hosts/Beter.Feed.TestingSandbox.Server -- catalogue ../../../cases ../../../doc/CASES.md`;
`dotnet run` runs the host in its project directory, so the two paths are relative to it.

## Active cases

| Case | Version | Class | Sport | Tags | Terminal | Duration (seconds) | Description |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | 2.0.0 | trading-content | 6 | content, trading-content, efootball | Finished | 581 | A message for an unknown match: in the first half of an Efootball (FIFA) match the trading channel delivers one Update whose `id` names a match the consumer never received; the match itself plays to the settled finish. |
| 2 | 2.0.0 | offsets | 6 | resilience, offsets, efootball | Finished | 581 | An older State after newer ones: in the first half of an Efootball (FIFA) match the trading channel delivers a RecoverySnapshot of a State two Updates old, under an offset lower than the last one seen; the match plays to the settled finish. |
| 3 | 2.0.0 | offsets | 6 | resilience, offsets, efootball | Finished | 581 | The same offset twice: in the first half of an Efootball (FIFA) match the trading channel delivers the newest State again as a RecoverySnapshot, under the offset of the Update before it; the match plays to the settled finish. |
| 4 | 2.0.0 | offsets | 6 | resilience, offsets, efootball | Finished | 581 | The same content under a new offset: in the first half of an Efootball (FIFA) match the trading channel delivers an Update that repeats the markets of the Update before it under a new offset; the match plays to the settled finish. |
| 5 | 2.0.0 | transport-faults | 6 | resilience, transport-faults, efootball | Finished | 581 | Heartbeat silence during play: in the first half of an Efootball (FIFA) match the heartbeats of all four channels stop for 15 seconds, three missed heartbeats, while the messages continue, then resume; the match plays to the settled finish. |
| 1001 | 2.0.0 | baseline | 6 | smoke, baseline, efootball | Finished | 701 | Regular Efootball (FIFA) match between two players, booked with Prematch and Live odds: booking, the switch from Prematch to Live before kick-off, both halves and the settled finish, on four channels. |
| 1002 | 2.0.0 | baseline | 6 | smoke, baseline, efootball | Finished | 662 | Efootball (FIFA) match of a bot league, booked with Prematch and Live odds: the Prematch markets, the switch to Live at the start, both halves and the settled finish, on four channels. |
| 1003 | 2.0.0 | connect-state | 6 | resilience, connect-state, efootball | Finished | 465 | Connect to a running match: the case starts in the first half of an Efootball (FIFA) match booked with Prematch and Live odds, so a connection receives the running match in the ConnectionSnapshot of each channel and the Updates up to the settled finish after it. |
| 1004 | 2.0.0 | connect-state | 6 | resilience, connect-state, efootball | Finished | 0 | Connect to a finished match: the case starts after the end of an Efootball (FIFA) match booked with Prematch and Live odds, so a connection receives the finished match in the ConnectionSnapshot of each channel; the one Update after it settles the markets. |
| 1005 | 2.0.0 | lifecycle | 6 | content, lifecycle, efootball | Canceled | 60 | Cancellation of a match before its start: an Efootball (FIFA) match is booked, never opens a market and is canceled; the client receives time_table and scoreboard according to the status of the match. |
| 1006 | 2.0.0 | lifecycle | 6 | content, lifecycle, efootball | Canceled | 151 | Cancellation of a match with markets before its start: an Efootball (FIFA) match is booked and opens Prematch markets, every outcome goes to Removed before the planned start, the match is canceled, and the last trading message carries every outcome as Resulted with the result Return. |
| 1007 | 2.0.0 | lifecycle | 6 | content, lifecycle, efootball | Canceled | 120 | Deletion of a match after publication: an Efootball (FIFA) match is booked, opens Prematch markets and is deleted before the start; the time_table State carries `deleted` and the status Canceled, and the markets close. |
| 1008 | 1.1.0 | lifecycle | 6 | content, lifecycle, efootball | Canceled | 102 | FIFA_technical_lose |
| 1011 | 2.0.0 | incidents-scoreboard | 6 | content, incidents-scoreboard, efootball | Finished | 759 | Scout Mode match with a penalty and a card: an Efootball (FIFA) match is played from its start to its finish 2:4 in Scout Mode with 17 incident types, among them goals, corners, free kicks and Dangerous situation windows, one of which holds a penalty, a red card and the missed penalty. |
| 1012 | 2.0.0 | trading-content | 6 | content, trading-content, efootball | Finished | 723 | Probability only: an Efootball (FIFA) match booked with Prematch and Live odds in which every outcome carries `probability` and neither `price` nor `prices`, as with Probability turned on and Odds turned off, from the first markets to the settled finish. |
| 1013 | 2.0.0 | trading-content | 6 | content, trading-content, efootball | Finished | 703 | Probability next to odds: an Efootball (FIFA) match booked with Prematch and Live odds in which every outcome carries `probability` together with `price` and `prices`, from the first markets to the settled finish. |
| 1015 | 2.0.0 | connect-state | 6 | resilience, connect-state, efootball | Finished | 691 | Booking while connected: an Efootball (FIFA) match booked with Prematch and Live odds arrives as a BookingSnapshot on the time_table and scoreboard channels, then plays by Updates, with the MatchSnapshot at the switch to Live, up to the settled finish. |
| 1016 | 2.0.0 | incidents-scoreboard | 6 | content, incidents-scoreboard, efootball | Finished | 729 | The result changes after the finish: an Efootball (FIFA) match finishes 2:2, the finish is undone in Trader Mode, the match returns to the second half, the settled markets reopen, two more goals are scored and the match finishes 4:3. |
| 1017 | 2.0.0 | incidents-scoreboard | 6 | content, incidents-scoreboard, efootball | Finished | 725 | Stages undone before the finish: in an Efootball (FIFA) match the first half ends and the break starts in Scout Mode, the match switches to Trader Mode and moves to the second half, two Undo incidents take it back to the break and then to the first half, and the match is played on through both halves to its finish 0:1. |
| 1018 | 2.0.0 | incidents-scoreboard | 6 | content, incidents-scoreboard, efootball | Finished | 581 | An incident of an unknown type: in the first half of an Efootball (FIFA) match the incident channel delivers an incident whose `type` (1091) the documentation does not list; the match plays to the settled finish. |
| 1019 | 2.0.0 | trading-content | 6 | content, trading-content, efootball | Finished | 581 | A market of an unknown type: in the first half of an Efootball (FIFA) match one trading Update carries a market with the id `[78,1,1,0,[]]`, a market type the documentation does not list; the match plays to the settled finish. |
| 1020 | 2.0.0 | console-settings | 6 | content, console-settings, efootball | Finished | 581 | The list of markets changes during the match: in the first half of an Efootball (FIFA) match the Total, Exact Score and Odd/Even markets leave the trading messages, as turned off in Market Customization, and from the start of the second half the Total markets are back. |
| 1021 | 1.1.0 | console-settings | 6 | content, console-settings, efootball | Finished | 539 | Change_odds_list |
| 1022 | 2.0.0 | baseline | 6 | smoke, baseline, efootball | Finished | 624 | Regular Efootball (FIFA) match between two players, booked with Live odds only: booking, the first markets at the switch to Live, both halves and the settled finish, on four channels. |
| 1024 | 2.0.0 | incidents-scoreboard | 6 | content, incidents-scoreboard, efootball | Finished | 591 | Goal cancelled in Scout Mode: an Efootball (FIFA) match is played in Scout Mode, its first goal is entered 7 seconds in, the match is suspended, and after the suspension Cancel_shot_on_target (1062) and Cancel_add_point (1032) take the score back from 0:1 to 0:0; the match is played on to its finish 6:2. |
| 2001 | 2.0.0 | baseline | 6 | smoke, baseline, efootball | Finished | 570 | Efootball Volta match (2x3 minutes) between two players, booked with Prematch and Live odds: booking, the Prematch markets, the switch to Live before kick-off, both halves and the settled finish, on four channels. |
| 2002 | 2.0.0 | baseline | 6 | smoke, baseline, efootball | Finished | 544 | Efootball Volta match (2x3 minutes) between two players, booked with Live odds only: booking, the first markets on the Live line, both halves and the settled finish, on four channels. |
| 3001 | 2.0.0 | baseline | 3 | smoke, baseline, counterstrike, timetable-fields | Finished | 177 | Counter-Strike 2 match between two teams over three maps, booked with Prematch and Live odds: booking, the lineup published into `participantStructure` before the start, the switch to Live, round and half markets by sub-interval, player props on the scoreboard and the settled finish, on four channels. |

## Retired ids

| Case | Retired on | Replaced by |
| --- | --- | --- |
| 1009 | 2026-11-12 | none |
| 1010 | 2026-11-12 | none |
| 1014 | 2026-11-12 | none |
| 1023 | 2026-12-18 | none |
| 2003 | 2026-12-18 | none |
