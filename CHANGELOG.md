# Changelog

Each line is one change a client sees: a case added, changed or retired, or a change of the contract. Newest first.

## Unreleased
- Changed case 1011 to 2.0.0: Scout Mode match with a penalty and a card: an Efootball (FIFA) match is played from its start to its finish 2:4 in Scout Mode with 17 incident types, among them goals, corners, free kicks and Dangerous situation windows, one of which holds a penalty, a red card and the missed penalty.
- Changed case 1017 to 2.0.0: Stages undone before the finish: in an Efootball (FIFA) match the first half ends and the break starts in Scout Mode, the match switches to Trader Mode and moves to the second half, two Undo incidents take it back to the break and then to the first half, and the match is played on through both halves to its finish 0:1.
- Changed case 1006 to 2.0.0: Cancellation of a match with markets before its start: an Efootball (FIFA) match is booked and opens Prematch markets, every outcome goes to Removed before the planned start, the match is canceled, and the last trading message carries every outcome as Resulted with the result Return.
- Added case 3001 2.0.0: Counter-Strike 2 match between two teams over three maps, booked with Prematch and Live odds: booking, the lineup published into `participantStructure` before the start, the switch to Live, round and half markets by sub-interval, player props on the scoreboard and the settled finish, on four channels.
- The cases at 2.0.0 hold less than their recordings: each leaves out the trading messages the feed sent more than 1 s after the last message of another channel, and the cases outside the `baseline` class keep the 10 markets open the longest and the markets their steps name. `source.authoredSteps` of a case gives both counts.
- Retired case 2003
- Retired case 1023
- Changed case 2002 to 2.0.0: Efootball Volta match (2x3 minutes) between two players, booked with Live odds only: booking, the first markets on the Live line, both halves and the settled finish, on four channels.
- Changed case 2001 to 2.0.0: Efootball Volta match (2x3 minutes) between two players, booked with Prematch and Live odds: booking, the Prematch markets, the switch to Live before kick-off, both halves and the settled finish, on four channels.
- Changed case 1022 to 2.0.0: Regular Efootball (FIFA) match between two players, booked with Live odds only: booking, the first markets at the switch to Live, both halves and the settled finish, on four channels.
- Changed case 1020 to 2.0.0: The list of markets changes during the match: in the first half of an Efootball (FIFA) match the Total, Exact Score and Odd/Even markets leave the trading messages, as turned off in Market Customization, and from the start of the second half the Total markets are back.
- Changed case 1019 to 2.0.0: A market of an unknown type: in the first half of an Efootball (FIFA) match one trading Update carries a market with the id `[78,1,1,0,[]]`, a market type the documentation does not list; the match plays to the settled finish.
- Changed case 1018 to 2.0.0: An incident of an unknown type: in the first half of an Efootball (FIFA) match the incident channel delivers an incident whose `type` (1091) the documentation does not list; the match plays to the settled finish.
- Changed case 1016 to 2.0.0: The result changes after the finish: an Efootball (FIFA) match finishes 2:2, the finish is undone in Trader Mode, the match returns to the second half, the settled markets reopen, two more goals are scored and the match finishes 4:3.
- Changed case 1015 to 2.0.0: Booking while connected: an Efootball (FIFA) match booked with Prematch and Live odds arrives as a BookingSnapshot on the time_table and scoreboard channels, then plays by Updates, with the MatchSnapshot at the switch to Live, up to the settled finish.
- Changed case 1013 to 2.0.0: Probability next to odds: an Efootball (FIFA) match booked with Prematch and Live odds in which every outcome carries `probability` together with `price` and `prices`, from the first markets to the settled finish.
- Changed case 1012 to 2.0.0: Probability only: an Efootball (FIFA) match booked with Prematch and Live odds in which every outcome carries `probability` and neither `price` nor `prices`, as with Probability turned on and Odds turned off, from the first markets to the settled finish.
- Changed case 1007 to 2.0.0: Deletion of a match after publication: an Efootball (FIFA) match is booked, opens Prematch markets and is deleted before the start; the time_table State carries `deleted` and the status Canceled, and the markets close.
- Changed case 1005 to 2.0.0: Cancellation of a match before its start: an Efootball (FIFA) match is booked, never opens a market and is canceled; the client receives time_table and scoreboard according to the status of the match.
- Changed case 1004 to 2.0.0: Connect to a finished match: the case starts after the end of an Efootball (FIFA) match booked with Prematch and Live odds, so a connection receives the finished match in the ConnectionSnapshot of each channel; the one Update after it settles the markets.
- Changed case 1003 to 2.0.0: Connect to a running match: the case starts in the first half of an Efootball (FIFA) match booked with Prematch and Live odds, so a connection receives the running match in the ConnectionSnapshot of each channel and the Updates up to the settled finish after it.
- Changed case 1002 to 2.0.0: Efootball (FIFA) match of a bot league, booked with Prematch and Live odds: the Prematch markets, the switch to Live at the start, both halves and the settled finish, on four channels.
- Changed case 1001 to 2.0.0: Regular Efootball (FIFA) match between two players, booked with Prematch and Live odds: booking, the switch from Prematch to Live before kick-off, both halves and the settled finish, on four channels.
- Changed case 5 to 2.0.0: Heartbeat silence during play: in the first half of an Efootball (FIFA) match the heartbeats of all four channels stop for 15 seconds, three missed heartbeats, while the messages continue, then resume; the match plays to the settled finish.
- Added case 4 2.0.0: The same content under a new offset: in the first half of an Efootball (FIFA) match the trading channel delivers an Update that repeats the markets of the Update before it under a new offset; the match plays to the settled finish.
- Added case 3 2.0.0: The same offset twice: in the first half of an Efootball (FIFA) match the trading channel delivers the newest State again as a RecoverySnapshot, under the offset of the Update before it; the match plays to the settled finish.
- Added case 2 2.0.0: An older State after newer ones: in the first half of an Efootball (FIFA) match the trading channel delivers a RecoverySnapshot of a State two Updates old, under an offset lower than the last one seen; the match plays to the settled finish.
- Changed case 1 to 2.0.0: A message for an unknown match: in the first half of an Efootball (FIFA) match the trading channel delivers one Update whose `id` names a match the consumer never received; the match itself plays to the settled finish.

- The image is built on the chiseled ASP.NET runtime image and holds its case files compressed: about 62 MB to pull
  instead of about 105 MB. It has no shell and no package manager, so `docker exec <container> sh` fails.

