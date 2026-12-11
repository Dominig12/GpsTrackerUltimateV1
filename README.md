# Station navigation / Telescience

Unified WPF prototype based on GpsTrackerUltimateV1 and TelepadGuru. Requires Windows, .NET 10 SDK and InterceptorTGUI.Sdk 1.0.0 from NuGet. Use only on servers permitting this automation.

1. Run Interceptor with authorized Gps and Telesci interfaces and actions enabled (see [Interceptor action documentation](https://github.com/Dominig12/InterceptorTGUI/blob/master/docs/ACTIONS.md)).
2. Open GPS and console normally in BYOND. Enter local endpoint, ReadKey and optional ActionKey. Select source and refresh/select console.
3. Load local DME and DMM, enter the actual live sector Z (not the DMM local layer). Current renderer supports a single DMM layer. Right mouse drag pans; wheel zooms; left click selects target.
4. Enter physical telepad origin (not computer position). Make manual jumps, then enter their actual GPS landing coordinates as lines: bearing elevation power X Y Z. Use two or more distinct non-edge jumps. Calculate calibration; ambiguous results require additional jumps. Recalibrate manually after crystal recalibration or changing pad/round. Model follows BlueMoon at commit 78b58d2452bda1a3f1f002d8f272578fdc7271f7 (no elevation offset).
5. Preview exact integer control solution, then Send or Receive. No action is issued by map click alone. Each parameter is reconciled with console state before proceeding; final dispatched status is not proof of game success.

Map rendering uses the existing IKVM DME/DMM parser, serialized background region drawing, viewport chunk eviction and a local disk PNG cache keyed by source file metadata. Clear %LOCALAPPDATA%/GpsTrackerUltimate/map-v1 to force regeneration. Map layer orientation and renderer output need validation against known in-game coordinates. No hidden game state is fetched. No keys are persisted.

Build: dotnet build GpsTrackerUltimateV1.sln -c Release. Windows CI verifies build after NuGet publication. Live BYOND action and visual validation remain required.
