# Station navigation / Telescience

Unified WPF prototype based on GpsTrackerUltimateV1 and TelepadGuru. Requires Windows, .NET 10 SDK and InterceptorTGUI.Sdk 1.0.0 from NuGet. Use only on servers permitting this automation.

1. Run Interceptor with authorized Gps and Telesci interfaces and actions enabled (see [Interceptor action documentation](https://github.com/Dominig12/InterceptorTGUI/blob/master/docs/ACTIONS.md)).
2. Open GPS and console normally in BYOND. Enter local endpoint, ReadKey and optional ActionKey. Select source and refresh/select console.
3. Load local DME and DMM, enter the actual live sector Z (not the DMM local layer). Current renderer supports a single DMM layer. Right mouse drag pans; wheel zooms; left click selects target.
4. Enter physical telepad origin (not computer position). Load the actual origin sector. Click Plan one calibration jump: it designs an experiment offline with distinct predicted landing tiles for every calibration offset and no map-edge clamping. Inspect the entire predicted landing area for safety, perform the recommended jump manually, then enter the observed GPS landing as bearing elevation power X Y Z. One planned jump suffices under the model. The inverse uses atan2 and square-root bounds derived from tile rounding; optional extra observations resolve ambiguity in unplanned jumps. No automatic calibration jumps are performed. Map dimensions must match live world bounds. Recalibrate manually after crystal recalibration or changing pad/round. Model follows BlueMoon at commit 78b58d2452bda1a3f1f002d8f272578fdc7271f7 (no elevation offset).
5. Preview exact integer control solution, then Send or Receive. No action is issued by map click alone. Each parameter is reconciled with console state before proceeding; final dispatched status is not proof of game success.

Map rendering uses the existing IKVM DME/DMM parser, serialized background region drawing, viewport chunk eviction and a local disk PNG cache keyed by source file metadata. Clear %LOCALAPPDATA%/GpsTrackerUltimate/map-v1 to force regeneration. Map layer orientation and renderer output need validation against known in-game coordinates. No hidden game state is fetched. No keys are persisted.

Build: dotnet build GpsTrackerUltimateV1.sln -c Release. Windows CI verifies build after NuGet publication. Live BYOND action and visual validation remain required.

Live integration: console discovery refreshes every two seconds; GPS and console datasets reconnect via the SDK. Stand on the physical pad and explicitly use current GPS as origin, plan a jump, perform it manually, and use current GPS as landing after the GPS update. Check that the selected GPS is the one you carried. Console dispatch and observed server messages are reported separately; never automatically retry teleports. Identical repeated console messages may leave the outcome unconfirmed.

CI includes a contract test against the published SDK using simulated HTTP/SSE responses: GPS baseline/update/disconnect, console feed, ordered setting confirmation, send/receive, stale state rejection, no retry after rejection. It does not replace a live BYOND test. The command workflow is shared with the WPF app.
