using System.Text.Json;

#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace BestCrush.Services;

public enum OverlayLayoutKind
{
    Profitability,
    Market,
    Crush,
    ControlBar,
    Forgemaging,
    Breeding,
    Pets,
    Journey,
    PopupCraft,
    PopupRunes,
    PopupPurchase,
    PopupPrices,
    PopupDetails,
    PopupPetFood,
    Runes,
    Foods,
    PopupCoefficient,
    PopupSummary
}

public sealed record OverlayWindowLayout(
    int X,
    int Y,
    int Width,
    int Height
);

public sealed class OverlayLayoutSettingsService
{
    private const string SettingsFileName =
        "overlay-layout.json";

    private readonly object _sync =
        new();

    private readonly string _settingsPath;

    public OverlayWindowLayout PlacePopupBeside(OverlayWindowLayout parent,OverlayWindowLayout popup,int minimumHeight=180)
    {
#if WINDOWS
        NativeRect bounds=new(){Left=parent.X,Top=parent.Y,Right=parent.X+parent.Width,Bottom=parent.Y+parent.Height};
        IntPtr monitor=MonitorFromRect(ref bounds,MonitorDefaultToNearest);
        MonitorInfo info=new(){Size=Marshal.SizeOf<MonitorInfo>()};
        if(monitor!=IntPtr.Zero && GetMonitorInfo(monitor,ref info))
            return CalculatePopupPlacement(parent,popup,new(info.Work.Left,info.Work.Top,
                info.Work.Right-info.Work.Left,info.Work.Bottom-info.Work.Top),minimumHeight:minimumHeight);
#endif
        return popup with {X=parent.X+parent.Width+8,Y=parent.Y};
    }

    internal static OverlayWindowLayout CalculatePopupPlacement(OverlayWindowLayout parent,OverlayWindowLayout popup,
        OverlayWindowLayout work,int minimumWidth=320,int minimumHeight=180)
    {
        const int gap=8;
        int workWidth=Math.Max(1,work.Width),workHeight=Math.Max(1,work.Height);
        int minWidth=Math.Min(Math.Max(1,minimumWidth),workWidth),minHeight=Math.Min(Math.Max(1,minimumHeight),workHeight);
        int width=Math.Clamp(popup.Width,minWidth,workWidth),height=Math.Clamp(popup.Height,minHeight,workHeight);
        int right=Math.Max(0,work.X+workWidth-(parent.X+parent.Width+gap));
        int left=Math.Max(0,parent.X-gap-work.X);
        bool useRight=right>=width || left<width && right>=left;
        int available=useRight?right:left;
        // Reduce an oversized popup only when there is a usable strip beside its parent.
        // If the parent fills the monitor, visibility takes precedence over unavoidable overlap.
        if(available>=minWidth)width=Math.Min(width,available);
        int x=useRight?parent.X+parent.Width+gap:parent.X-gap-width;
        return new(Math.Clamp(x,work.X,work.X+workWidth-width),Math.Clamp(parent.Y,work.Y,work.Y+workHeight-height),width,height);
    }

    private Dictionary<
        OverlayLayoutKind,
        OverlayWindowLayout>
        _layouts;

    public OverlayLayoutSettingsService() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BestCrush", "Settings", SettingsFileName)) { }

    internal OverlayLayoutSettingsService(string settingsPath)
    {
        _settingsPath = settingsPath;
        _layouts = LoadLayouts();
    }

    public OverlayWindowLayout GetDefaultLayout(
        OverlayLayoutKind kind)
    {
        return kind switch
        {
            OverlayLayoutKind.Profitability =>
                new OverlayWindowLayout(
                    40,
                    70,
                    340,
                    432
                ),

            OverlayLayoutKind.Market =>
                new OverlayWindowLayout(
                    395,
                    70,
                    330,
                    300
                ),

            OverlayLayoutKind.Crush =>
                new OverlayWindowLayout(
                    750,
                    80,
                    390,
                    520
                ),

            OverlayLayoutKind.ControlBar =>
                new OverlayWindowLayout(
                    210,
                    5,
                    340,
                    50
                ),

            OverlayLayoutKind.Forgemaging => new(440, 70, 740, 480),
            OverlayLayoutKind.Breeding => new(850, 70, 400, 540),
            OverlayLayoutKind.Pets => new(440, 120, 390, 540),
            OverlayLayoutKind.Runes => new(850, 120, 280, 200),
            OverlayLayoutKind.Foods => new(850, 120, 480, 280),
            OverlayLayoutKind.Journey => new(850, 120, 390, 500),
            OverlayLayoutKind.PopupCraft => new(500, 150, 360, 180),
            OverlayLayoutKind.PopupRunes => new(500, 150, 500, 320),
            OverlayLayoutKind.PopupPurchase => new(500, 150, 340, 92),
            OverlayLayoutKind.PopupPrices => new(500, 150, 340, 220),
            OverlayLayoutKind.PopupCoefficient => new(500, 150, 340, 92),
            OverlayLayoutKind.PopupSummary => new(500, 150, 388, 180),
            OverlayLayoutKind.PopupDetails => new(500, 150, 360, 260),
            OverlayLayoutKind.PopupPetFood => new(500, 150, 340, 270),
            _ =>
                throw new ArgumentOutOfRangeException(
                    nameof(kind)
                )
        };
    }

    public OverlayWindowLayout GetLayout(
        OverlayLayoutKind kind)
    {
        lock (_sync)
        {
            return _layouts.TryGetValue(
                kind,
                out OverlayWindowLayout? layout
            )
                ? layout
                : GetDefaultLayout(
                    kind
                );
        }
    }

    public OverlayWindowLayout
        GetValidatedLayout(
            OverlayLayoutKind kind,
            int minimumWidth,
            int minimumHeight,
            bool allowResize)
    {
        OverlayWindowLayout layout =
            GetLayout(
                kind
            );

        if (!allowResize)
        {
            OverlayWindowLayout defaults =
                GetDefaultLayout(
                    kind
                );

            layout =
                layout with
                {
                    Width =
                        defaults.Width,

                    Height =
                        defaults.Height
                };
        }

        OverlayWindowLayout constrained =
            ConstrainToVisibleScreen(
                layout,
                minimumWidth,
                minimumHeight
            );

        if (constrained != layout)
        {
            SaveLayout(
                kind,
                constrained
            );
        }

        return constrained;
    }

    public void SaveLayout(
        OverlayLayoutKind kind,
        OverlayWindowLayout layout)
    {
        lock (_sync)
        {
            _layouts[kind] =
                layout;

            PersistLocked();
        }
    }

    public void ResetAll()
    {
        lock (_sync)
        {
            _layouts =
                CreateDefaultLayouts();

            PersistLocked();
        }
    }

    public OverlayWindowLayout
        ConstrainToVisibleScreen(
            OverlayWindowLayout layout,
            int minimumWidth,
            int minimumHeight)
    {
#if WINDOWS
        NativeRect proposed =
            new()
            {
                Left =
                    layout.X,

                Top =
                    layout.Y,

                Right =
                    layout.X +
                    Math.Max(
                        1,
                        layout.Width
                    ),

                Bottom =
                    layout.Y +
                    Math.Max(
                        1,
                        layout.Height
                    )
            };

        IntPtr monitor =
            MonitorFromRect(
                ref proposed,
                MonitorDefaultToNearest
            );

        if (monitor ==
            IntPtr.Zero)
        {
            return layout;
        }

        MonitorInfo monitorInfo =
            new()
            {
                Size =
                    Marshal.SizeOf<
                        MonitorInfo>()
            };

        if (!GetMonitorInfo(
            monitor,
            ref monitorInfo))
        {
            return layout;
        }

        NativeRect work =
            monitorInfo.Work;

        int workWidth =
            Math.Max(
                1,
                work.Right -
                work.Left
            );

        int workHeight =
            Math.Max(
                1,
                work.Bottom -
                work.Top
            );

        int effectiveMinimumWidth =
            Math.Min(
                Math.Max(
                    1,
                    minimumWidth
                ),
                workWidth
            );

        int effectiveMinimumHeight =
            Math.Min(
                Math.Max(
                    1,
                    minimumHeight
                ),
                workHeight
            );

        int width =
            Math.Clamp(
                layout.Width,
                effectiveMinimumWidth,
                workWidth
            );

        int height =
            Math.Clamp(
                layout.Height,
                effectiveMinimumHeight,
                workHeight
            );

        int maximumX =
            work.Right -
            width;

        int maximumY =
            work.Bottom -
            height;

        int x =
            Math.Clamp(
                layout.X,
                work.Left,
                maximumX
            );

        int y =
            Math.Clamp(
                layout.Y,
                work.Top,
                maximumY
            );

        return new OverlayWindowLayout(
            x,
            y,
            width,
            height
        );
#else
        return layout with
        {
            Width =
                Math.Max(
                    minimumWidth,
                    layout.Width
                ),

            Height =
                Math.Max(
                    minimumHeight,
                    layout.Height
                )
        };
#endif
    }

    private Dictionary<
        OverlayLayoutKind,
        OverlayWindowLayout>
        LoadLayouts()
    {
        Dictionary<
            OverlayLayoutKind,
            OverlayWindowLayout>
            result =
                CreateDefaultLayouts();

        try
        {
            if (!File.Exists(
                _settingsPath))
            {
                return result;
            }

            string json =
                File.ReadAllText(
                    _settingsPath
                );

            Dictionary<
                string,
                OverlayWindowLayout>?
                stored =
                    JsonSerializer
                        .Deserialize<
                            Dictionary<
                                string,
                                OverlayWindowLayout>>(
                            json
                        );

            if (stored is null)
            {
                return result;
            }

            foreach (
                KeyValuePair<
                    string,
                    OverlayWindowLayout>
                entry
                in stored)
            {
                if (Enum.TryParse(
                    entry.Key,
                    ignoreCase: true,
                    out OverlayLayoutKind
                        kind))
                {
                    // Replace the former purchase default; retain custom sizes and positions.
                    result[kind] = kind == OverlayLayoutKind.PopupPurchase && entry.Value.Height == 180
                        ? entry.Value with { Height = 92 } : entry.Value;
                }
            }
        }
        catch
        {
            // Un fichier de layout corrompu ne doit
            // jamais empêcher BestCrush de démarrer.
        }

        return result;
    }

    private void PersistLocked()
    {
        try
        {
            string? directory =
                Path.GetDirectoryName(
                    _settingsPath
                );

            if (!string.IsNullOrWhiteSpace(
                directory))
            {
                Directory.CreateDirectory(
                    directory
                );
            }

            Dictionary<
                string,
                OverlayWindowLayout>
                serializable =
                    _layouts
                        .ToDictionary(
                            entry =>
                                entry.Key
                                    .ToString(),

                            entry =>
                                entry.Value,

                            StringComparer
                                .Ordinal
                        );

            string json =
                JsonSerializer
                    .Serialize(
                        serializable,
                        new JsonSerializerOptions
                        {
                            WriteIndented =
                                true
                        }
                    );

            string temporaryPath =
                _settingsPath +
                ".tmp";

            File.WriteAllText(
                temporaryPath,
                json
            );

            File.Move(
                temporaryPath,
                _settingsPath,
                overwrite: true
            );
        }
        catch
        {
            // Une préférence de fenêtre ne doit
            // jamais interrompre BestCrush.
        }
    }

    private Dictionary<
        OverlayLayoutKind,
        OverlayWindowLayout>
        CreateDefaultLayouts()
    {
        return new Dictionary<
            OverlayLayoutKind,
            OverlayWindowLayout>
        {
            [
                OverlayLayoutKind
                    .Profitability
            ] =
                GetDefaultLayout(
                    OverlayLayoutKind
                        .Profitability
                ),

            [
                OverlayLayoutKind
                    .Market
            ] =
                GetDefaultLayout(
                    OverlayLayoutKind
                        .Market
                ),

            [
                OverlayLayoutKind
                    .Crush
            ] =
                GetDefaultLayout(
                    OverlayLayoutKind
                        .Crush
                ),

            [
                OverlayLayoutKind
                    .ControlBar
            ] =
                GetDefaultLayout(
                    OverlayLayoutKind
                        .ControlBar
                )
        };
    }

#if WINDOWS
    private const uint
        MonitorDefaultToNearest =
            0x00000002;

    [StructLayout(
        LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(
        LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr
        MonitorFromRect(
            ref NativeRect rectangle,
            uint flags
        );

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Auto)]
    [return: MarshalAs(
        UnmanagedType.Bool)]
    private static extern bool
        GetMonitorInfo(
            IntPtr monitor,
            ref MonitorInfo monitorInfo
        );
#endif
}
