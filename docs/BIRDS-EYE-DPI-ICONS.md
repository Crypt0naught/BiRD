# Bird's Eye shortcut DPI fix

The old chat paint code scaled fixed 27×28 coordinates by DeviceDpi while its
native button could remain only 36 physical pixels wide. At 150%, that draws
past the button's right and bottom edges. The Codex mark used a different rule:
DPI-scaled inset inside an already physical client rectangle. This matches the
reported clipped chat bubble and undersized adjacent Codex mark.

The shared `BirdsEyeHeader` now computes 36 logical pixel squares and 12 logical
pixel gaps from one DPI baseline. Handle creation and DpiChangedAfterParent reset
those metrics; repeated parent scaling does not multiply an earlier size.
The title remains adjacent and gives up width first in a constrained sidebar.
Exactly two shortcuts and their existing actions remain.

Both icon drawings use a centered square derived from the actual ClientRectangle.
The chat geometry has no DeviceDpi multiplier. Text-button physical minimum and
padding settings do not override shortcut sizing. Drawing remains inset from the
native rounded button region, including constrained/nonsquare client faces.

`brd birdseye-header-dpi-selftest --out test-results/header-dpi` renders native
buttons at 100%, 125%, 150% and 200% through the same logical-metrics path used by
the runtime DPI handlers. It verifies size/gaps, DPI round trips, repeated parent
scaling, the 253px screenshot-width constraint, distinct actions, and complete
right edge/tail ink inside the native rounded region at 24–72px actual sizes.
These are offscreen scale-aware fixture renders; monitor settings are unchanged.
The physical Workstation-2 DPI-transition acceptance remains a separate live check.

The source change also passes existing sidebar light/dark/layout regressions and
Viewer/Nest workspace preview checks. Generated PNGs and logs are local ignored
artifacts under `test-results/header-dpi`, including `header-dpi-comparison.png`.
