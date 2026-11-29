global using System.Drawing;
using System.Diagnostics;
using System.Text.Json;
using BetterRemoteDesktop;

int checks = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
long now = Stopwatch.Frequency;
void Advance(int ms) => now += Stopwatch.Frequency * ms / 1000;
var context = new TypingCaretCache.Context(1, 2, 3);
TypingCaret caret = new(new(-500, 50, 1, 20), new(-1000, 0, 900, 600), 1, "win32", Editable: true);
var cache = new TypingCaretCache(() => now);
var provider = new TaskCompletionSource<TypingCaret?>();
int queries = 0;
Task<TypingCaret?> Query() { queries++; return provider.Task; }
Check(cache.Read(context, Query) is null, "cold cache never fabricates a target");
for (int i = 0; i < 100; i++) cache.Read(context, Query);
Check(queries == 1, "hung provider has one outstanding query and no queue");
Advance(600); provider.SetResult(caret);
Check(cache.Read(context, Query) is null, "late result is aged from request time");
provider = new(); Advance(160); cache.Read(context, Query); provider.SetResult(caret);
Check(cache.Read(context, Query) is { } fresh && fresh.Bounds == caret.Bounds && fresh.ObservedAt > 0, "fresh result retains its original observation time");
Check(cache.Read(context with { Focus = 99 }, Query) is null, "focus HWND change rejects old coordinates");
Check(cache.Read(context with { Revision = 99 }, Query) is null, "desktop generation change rejects old coordinates");
cache.Invalidate();
Check(cache.Read(context, Query) is null, "invalidation rejects completed work from an earlier desktop");
var failure = new TypingCaretCache(() => now);
failure.Read(context, () => Task.FromException<TypingCaret?>(new InvalidOperationException("synthetic provider")));
Check(failure.Read(context, Query) is null, "provider failure is unavailable and never escapes");
var report = new TextFocusReporter();
var desktop = new Rectangle(-1920, -100, 3840, 1180);
var state = report.Observe(caret, desktop, 5);
Check(state.CaretValid && state.FocusedEditable && state.Caret?.X == -500 && state.Desktop.X == -1920, "physical pixels preserve negative monitor origin");
var readOnly = report.Observe(caret with { Editable = false }, desktop, 5);
Check(readOnly.CaretValid && !readOnly.FocusedEditable && readOnly.Caret is not null, "located read-only caret is distinct from confirmed editable focus");
var unknown = report.Observe(caret with { Editable = null }, desktop, 5);
Check(unknown.CaretValid && !unknown.FocusedEditable, "unknown native editability retains geometry without promising automatic focus");
foreach (string source in new[] { "uia", "win32+uia" })
{
    var ambiguous = report.Observe(caret with { Source = source }, desktop, 5);
    Check(ambiguous.CaretValid && !ambiguous.FocusedEditable, "provider writable claim cannot promote " + source + " geometry");
}
var verified = report.Observe(caret with { Source = "uia", EditabilityVerified = true }, desktop, 5);
Check(verified.CaretValid && verified.FocusedEditable && verified.VerifiedEditableCaret && verified.Source == "uia",
    "provider-verified accessibility caret crosses the same bridge with its original source");
Check(!report.Observe(caret with { Source = "uia", Editable = false, EditabilityVerified = true }, desktop, 5).VerifiedEditableCaret,
    "verification cannot promote a read-only observation");
var lost = report.Observe(null, desktop, 5);
Check(!lost.CaretValid && lost.Caret is null && lost.Sequence > state.Sequence && lost.Session == state.Session, "focus loss explicitly clears coordinates with advancing sequence");
Check(new TextFocusReporter().Observe(caret, desktop, 5).Session != state.Session, "new authorized connection has a distinct metadata scope");
Check(!report.Observe(caret with { Bounds = new(4000, 0, 1, 20) }, desktop, 5).CaretValid, "off-desktop caret cannot light the indicator");
Check(!report.Observe(caret with { Field = new(0, 0, 20, 20) }, desktop, 5).CaretValid, "caret must intersect the reported control");
Check(!report.Observe(caret, Rectangle.Empty, 6).CaretValid, "unknown desktop geometry is unavailable");
Check(!report.Observe(caret with { Bounds = new(0, 0, 1, 500) }, desktop, 5).CaretValid, "implausible caret size is unavailable");
string json = JsonSerializer.Serialize(state, new JsonSerializerOptions(JsonSerializerDefaults.Web));
Check(!json.Contains("window", StringComparison.OrdinalIgnoreCase) && !json.Contains("field", StringComparison.OrdinalIgnoreCase) && state.ValidForMs == 500, "wire exposes only ephemeral geometry and remaining freshness budget");
Check(!report.Observe(caret with { ObservedAt = Stopwatch.GetTimestamp() - Stopwatch.Frequency }, desktop, 5).CaretValid, "already expired provider sample cannot be revived by serialization");
Console.WriteLine($"Text focus checks passed: {checks}. Synthetic providers and geometry only; no desktop, account, input or video.");
