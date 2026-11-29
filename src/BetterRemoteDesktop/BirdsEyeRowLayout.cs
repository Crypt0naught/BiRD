namespace BetterRemoteDesktop;

// Geometry belongs to the pane, not the window. Compact rows give the machine
// its own full-width heading; indicator hit targets can never consume its name.
internal sealed class BirdsEyeRowLayout
{
    internal bool Compact { get; }
    internal Rectangle Online, Name, Viewers, Activity, Notice, Local;
    internal int Height { get; }
    internal BirdsEyeRowLayout(int width, int line, float scale)
    {
        int S(int value) => (int)Math.Ceiling(value * scale);
        int pad = S(4), icon = S(32), heading = Math.Max(line, S(26));
        width = Math.Max(1, width);
        Compact = width < S(620);
        Online = new(0, 0, S(26), heading);
        if (Compact)
        {
            Name = new(S(28), 0, Math.Max(1, width - S(32)), heading);
            int columns = Math.Max(1, Math.Min(4, (width - 2 * pad) / icon));
            Rectangle Slot(int index) => new(pad + index % columns * icon, heading + index / columns * icon, icon, icon);
            Viewers = Slot(0); Activity = Slot(1); Notice = Slot(2); Local = Slot(3);
            Height = Local.Bottom + pad;
        }
        else
        {
            int indicators = icon * 4;
            Name = new(S(28), 0, width - indicators - S(32), Math.Max(heading, icon));
            Rectangle Slot(int index) => new(width - indicators + index * icon, (Name.Height - icon) / 2, icon, icon);
            Viewers = Slot(0); Activity = Slot(1); Notice = Slot(2); Local = Slot(3);
            Height = Name.Height + pad;
        }
    }
    internal Rectangle Cell(int column) => column switch
    { 0 => Online, 2 => Viewers, 3 => Activity, 4 => Notice, 5 => Local, _ => Name };
    internal int Hit(Point point) => Viewers.Contains(point) ? 2 : Activity.Contains(point) ? 3 :
        Notice.Contains(point) ? 4 : Local.Contains(point) ? 5 : 1;
    internal BirdsEyeRowLayout At(int top)
    {
        Online.Offset(0, top); Name.Offset(0, top); Viewers.Offset(0, top); Activity.Offset(0, top);
        Notice.Offset(0, top); Local.Offset(0, top);
        return this;
    }
}
