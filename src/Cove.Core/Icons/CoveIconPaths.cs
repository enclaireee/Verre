using System.Globalization;

namespace Cove.Core.Icons;

/// <summary>
/// Platform-agnostic 24x24 rounded-stroke (1.65px) Cove Indirect Glass vector icon paths
/// shared across Cove.Compose (Direct2D PathGeometry) and Cove.DesignSystem (WPF Geometry).
/// </summary>
public static class CoveIconPaths
{
    public const string CoveMark = "M 5,5 H 8.5 V 7.5 A 1.5,1.5 0 0 0 10,9 H 14 A 1.5,1.5 0 0 0 15.5,7.5 V 5 H 19 A 2.5,2.5 0 0 1 21.5,7.5 V 16.5 A 2.5,2.5 0 0 1 19,19 H 5 A 2.5,2.5 0 0 1 2.5,16.5 V 7.5 A 2.5,2.5 0 0 1 5,5 Z M 9,12.5 H 15";
    public const string ControlCenter = "M 6,4 H 18 A 4,4 0 0 1 18,12 H 6 A 4,4 0 0 1 6,4 Z M 6,14 H 18 A 4,4 0 0 1 18,22 H 6 A 4,4 0 0 1 6,14 Z M 9,8 A 1.5,1.5 0 1 0 6,8 A 1.5,1.5 0 1 0 9,8 M 18,18 A 1.5,1.5 0 1 0 15,18 A 1.5,1.5 0 1 0 18,18";

    public const string Wifi = "M 2,8.8 C 7.5,3.7 16.5,3.7 22,8.8 M 5.5,12.5 C 9.1,9.2 14.9,9.2 18.5,12.5 M 9,16.2 C 10.7,14.6 13.3,14.6 15,16.2 M 12,19.8 A 0.8,0.8 0 1 0 12,19.79";
    public const string WifiOff = "M 2,2 L 22,22 M 8.5,5.2 C 13.2,4.3 18.3,5.5 22,8.8 M 2,8.8 C 3.4,7.5 4.9,6.5 6.5,5.9 M 5.5,12.5 C 7.4,10.7 9.8,9.9 12.2,10 M 15.8,10.8 C 16.8,11.2 17.7,11.8 18.5,12.5 M 9,16.2 C 10.7,14.6 13.3,14.6 15,16.2 M 12,19.8 A 0.8,0.8 0 1 0 12,19.79";
    public const string Bluetooth = "M 7,7 L 17,17 L 12,22 V 2 L 17,7 L 7,17";

    public const string SpeakerHigh = "M 11,5 L 6,9 H 2 V 15 H 6 L 11,19 Z M 15.5,8.5 C 17.2,10.2 17.2,13.8 15.5,15.5 M 18.8,5.8 C 21.8,9.1 21.8,14.9 18.8,18.2";
    public const string SpeakerLow = "M 11,5 L 6,9 H 2 V 15 H 6 L 11,19 Z M 15.5,8.8 C 17.1,10.5 17.1,13.5 15.5,15.2";
    public const string SpeakerMute = "M 11,5 L 6,9 H 2 V 15 H 6 L 11,19 Z M 16,9 L 22,15 M 22,9 L 16,15";

    public const string Mic = "M 12,2 A 3,3 0 0 0 9,5 V 12 A 3,3 0 0 0 15,12 V 5 A 3,3 0 0 0 12,2 Z M 19,10 V 12 A 7,7 0 0 1 5,12 V 10 M 12,19 V 22 M 8,22 H 16";
    public const string MicOff = "M 2,2 L 22,22 M 15,9.3 V 5 A 3,3 0 0 0 9.6,3.2 M 9,9 V 12 A 3,3 0 0 0 14.1,14.1 M 19,10 V 12 A 7,7 0 0 1 17.2,16.7 M 5,10 V 12 A 7,7 0 0 0 14.9,18.4 M 12,19 V 22 M 8,22 H 16";
    public const string Camera = "M 15,10 L 20,7 V 17 L 15,14 Z M 3,6 H 13 A 2,2 0 0 1 15,8 V 16 A 2,2 0 0 1 13,18 H 3 A 2,2 0 0 1 1,16 V 8 A 2,2 0 0 1 3,6 Z";

    public const string Sun = "M 12,7 A 5,5 0 1 0 12,17 A 5,5 0 1 0 12,7 Z M 12,1.5 V 3.5 M 12,20.5 V 22.5 M 4.6,4.6 L 6,6 M 18,18 L 19.4,19.4 M 1.5,12 H 3.5 M 20.5,12 H 22.5 M 4.6,19.4 L 6,18 M 18,6 L 19.4,4.6";
    public const string Moon = "M 20.5,14.2 A 8.5,8.5 0 1 1 9.8,3.5 A 6.8,6.8 0 0 0 20.5,14.2 Z";
    public const string Coffee = "M 17,8 H 18.5 A 3.5,3.5 0 0 1 18.5,15 H 17 M 3,8 H 17 V 16 A 4,4 0 0 1 13,20 H 7 A 4,4 0 0 1 3,16 Z M 7,2.5 V 5 M 11,2.5 V 5 M 15,2.5 V 5";

    public const string Cpu = "M 7,7 H 17 V 17 H 7 Z M 4,9 H 7 M 4,15 H 7 M 17,9 H 20 M 17,15 H 20 M 9,4 V 7 M 15,4 V 7 M 9,17 V 20 M 15,17 V 20";
    public const string Calendar = "M 5,5 H 19 A 2,2 0 0 1 21,7 V 19 A 2,2 0 0 1 19,21 H 5 A 2,2 0 0 1 3,19 V 7 A 2,2 0 0 1 5,5 Z M 3,10 H 21 M 8,3 V 6 M 16,3 V 6";
    public const string Timer = "M 10,2 H 14 M 12,14 L 15,11 M 12,6 A 8,8 0 1 0 12,22 A 8,8 0 1 0 12,6 Z";

    public const string Search = "M 11,4 A 7,7 0 1 0 11,18 A 7,7 0 1 0 11,4 Z M 20,20 L 16.2,16.2";
    public const string Clipboard = "M 9,3 H 15 A 1,1 0 0 1 16,4 V 6 A 1,1 0 0 1 15,7 H 9 A 1,1 0 0 1 8,6 V 4 A 1,1 0 0 1 9,3 Z M 16,5 H 18 A 2,2 0 0 1 20,7 V 19 A 2,2 0 0 1 18,21 H 6 A 2,2 0 0 1 4,19 V 7 A 2,2 0 0 1 6,5 H 8";
    public const string Note = "M 5,3 H 19 A 2,2 0 0 1 21,5 V 15 L 15,21 H 5 A 2,2 0 0 1 3,19 V 5 A 2,2 0 0 1 5,3 Z M 15,15 V 21 M 15,15 H 21 M 8,9 H 16 M 8,13 H 12";
    public const string ScanText = "M 3,7 V 5 A 2,2 0 0 1 5,3 H 7 M 17,3 H 19 A 2,2 0 0 1 21,5 V 7 M 21,17 V 19 A 2,2 0 0 1 19,21 H 17 M 7,21 H 5 A 2,2 0 0 1 3,19 V 17 M 7,9 H 17 M 7,12 H 15 M 7,15 H 12";
    public const string Pipette = "M 19,3 A 2.1,2.1 0 0 1 21,5 L 17.5,8.5 L 15.5,6.5 Z M 14.5,5.5 L 18.5,9.5 M 16.5,9.5 L 9,17 L 5,18 L 6,14 L 13.5,6.5";
    public const string Crop = "M 6,2 V 16 A 2,2 0 0 0 8,18 H 22 M 2,6 H 16 A 2,2 0 0 1 18,8 V 22";
    public const string Folder = "M 3,6 A 2,2 0 0 1 5,4 H 9.5 L 11.5,7 H 19 A 2,2 0 0 1 21,9 V 18 A 2,2 0 0 1 19,20 H 5 A 2,2 0 0 1 3,18 Z";
    public const string FileDoc = "M 6,3 H 14 L 19,8 V 20 A 1,1 0 0 1 18,21 H 6 A 1,1 0 0 1 5,20 V 4 A 1,1 0 0 1 6,3 Z M 14,3 V 8 H 19";
    public const string Music = "M 9,18 V 5 L 20,3 V 16 M 9,18 A 2.5,2.5 0 1 0 4,18 A 2.5,2.5 0 1 0 9,18 M 20,16 A 2.5,2.5 0 1 0 15,16 A 2.5,2.5 0 1 0 20,16";
    public const string Sparkles = "M 12,3 L 14,9 L 20,11 L 14,13 L 12,19 L 10,13 L 4,11 L 10,9 Z";

    public const string Settings = "M 12,8.5 A 3.5,3.5 0 1 0 12,15.5 A 3.5,3.5 0 1 0 12,8.5 Z M 19.4,15 A 1.65,1.65 0 0 0 19.7,16.8 L 19.8,16.9 A 2,2 0 1 1 17,19.7 L 16.9,19.6 A 1.65,1.65 0 0 0 15.1,19.3 A 1.65,1.65 0 0 0 14,20.8 V 21 A 2,2 0 1 1 10,21 V 20.9 A 1.65,1.65 0 0 0 8.9,19.4 A 1.65,1.65 0 0 0 7.1,19.7 L 7,19.8 A 2,2 0 1 1 4.2,17 L 4.3,16.9 A 1.65,1.65 0 0 0 4.6,15.1 A 1.65,1.65 0 0 0 3.1,14 H 3 A 2,2 0 1 1 3,10 H 3.1 A 1.65,1.65 0 0 0 4.6,8.9 A 1.65,1.65 0 0 0 4.3,7.1 L 4.2,7 A 2,2 0 1 1 7,4.2 L 7.1,4.3 A 1.65,1.65 0 0 0 8.9,4.6 H 9 A 1.65,1.65 0 0 0 10,3.1 V 3 A 2,2 0 1 1 14,3 V 3.1 A 1.65,1.65 0 0 0 15,4.6 A 1.65,1.65 0 0 0 16.8,4.3 L 16.9,4.2 A 2,2 0 1 1 19.7,7 L 19.6,7.1 A 1.65,1.65 0 0 0 19.3,8.9 V 9 A 1.65,1.65 0 0 0 20.8,10 H 21 A 2,2 0 1 1 21,14 H 20.9 A 1.65,1.65 0 0 0 19.4,15 Z";
    public const string Lock = "M 5,11 H 19 A 2,2 0 0 1 21,13 V 19 A 2,2 0 0 1 19,21 H 5 A 2,2 0 0 1 3,19 V 13 A 2,2 0 0 1 5,11 Z M 7,11 V 7 A 5,5 0 0 1 17,7 V 11";
    public const string Power = "M 12,3 V 11 M 6.6,6.6 A 8,8 0 1 0 17.4,6.6";
    public const string Trash = "M 3,6 H 21 M 8,6 V 4 A 1,1 0 0 1 9,3 H 15 A 1,1 0 0 1 16,4 V 6 M 6,6 L 7,20 A 1.5,1.5 0 0 0 8.5,21 H 15.5 A 1.5,1.5 0 0 0 17,20 L 18,6 M 10,11 V 17 M 14,11 V 17";
    public const string Copy = "M 9,9 H 19 A 2,2 0 0 1 21,11 V 19 A 2,2 0 0 1 19,21 H 9 A 2,2 0 0 1 7,19 V 11 A 2,2 0 0 1 9,9 Z M 5,15 H 4 A 2,2 0 0 1 2,13 V 5 A 2,2 0 0 1 4,3 H 14 A 2,2 0 0 1 16,5 V 6";
    public const string Save = "M 5,3 H 16 L 20,7 V 19 A 2,2 0 0 1 18,21 H 5 A 2,2 0 0 1 3,19 V 5 A 2,2 0 0 1 5,3 Z M 7,3 V 8 H 15 V 3 M 7,21 V 14 H 17 V 21";
    public const string Code = "M 8,7 L 3,12 L 8,17 M 16,7 L 21,12 L 16,17 M 13.5,5 L 10.5,19";
    public const string ExternalWindow = "M 14,3 H 21 V 10 M 10,14 L 21,3 M 18,13 V 19 A 2,2 0 0 1 16,21 H 5 A 2,2 0 0 1 3,19 V 8 A 2,2 0 0 1 5,6 H 11";
    public const string Unpin = "M 2,2 L 22,22 M 12,17 V 22 M 9,4 H 17 L 15.5,11 L 17,12.5 M 6,14 H 14 M 8.5,11 L 6,14";
    public const string PauseOutline = "M 6,5 H 10 V 19 H 6 Z M 14,5 H 18 V 19 H 14 Z";
    public const string PlayOutline = "M 6,4 L 20,12 L 6,20 Z";
    public const string Minimize = "M 5,12 H 19";
    public const string TopBarLayout = "M 4,4 H 20 A 2,2 0 0 1 22,6 V 18 A 2,2 0 0 1 20,20 H 4 A 2,2 0 0 1 2,18 V 6 A 2,2 0 0 1 4,4 Z M 2,9 H 22";
    public const string DockLayout = "M 4,4 H 20 A 2,2 0 0 1 22,6 V 18 A 2,2 0 0 1 20,20 H 4 A 2,2 0 0 1 2,18 V 6 A 2,2 0 0 1 4,4 Z M 7,16 H 17";
    public const string NotchPill = "M 4,4 H 20 A 2,2 0 0 1 22,6 V 18 A 2,2 0 0 1 20,20 H 4 A 2,2 0 0 1 2,18 V 6 A 2,2 0 0 1 4,4 Z M 8,4 V 7 A 2,2 0 0 0 10,9 H 14 A 2,2 0 0 0 16,7 V 4";
    public const string LayoutGrid = "M 3,3 H 10 V 10 H 3 Z M 14,3 H 21 V 10 H 14 Z M 3,14 H 10 V 21 H 3 Z M 14,14 H 21 V 21 H 14 Z";
    public const string Layers = "M 12,3 L 2,8 L 12,13 L 22,8 Z M 2,13 L 12,18 L 22,13 M 2,17.5 L 12,22 L 22,17.5";
    public const string Palette = "M 12,3 A 9,9 0 1 0 12,21 H 13.5 A 2.5,2.5 0 0 0 15.5,16.9 A 1.5,1.5 0 0 1 16.7,14.5 H 18 A 3,3 0 0 0 21,11.5 A 8.5,8.5 0 0 0 12,3 Z M 7.5,10.5 A 1,1 0 1 0 7.5,10.49 M 11,7.5 A 1,1 0 1 0 11,7.49 M 15.5,8.5 A 1,1 0 1 0 15.5,8.49";
    public const string Keyboard = "M 3,6 H 21 A 2,2 0 0 1 23,8 V 16 A 2,2 0 0 1 21,18 H 3 A 2,2 0 0 1 1,16 V 8 A 2,2 0 0 1 3,6 Z M 6,10 H 6.5 M 10,10 H 10.5 M 14,10 H 14.5 M 18,10 H 18.5 M 7,14 H 17";
    public const string Sliders = "M 4,6 H 20 M 4,12 H 20 M 4,18 H 20 M 9,4 V 8 M 15,10 V 14 M 11,16 V 20";
    public const string ImageFrame = "M 4,4 H 20 A 2,2 0 0 1 22,6 V 18 A 2,2 0 0 1 20,20 H 4 A 2,2 0 0 1 2,18 V 6 A 2,2 0 0 1 4,4 Z M 8.5,9.5 A 1.5,1.5 0 1 0 8.5,9.49 M 22,15 L 17,10 L 6,20";
    public const string Globe = "M 12,2 A 10,10 0 1 0 12,22 A 10,10 0 1 0 12,2 Z M 2,12 H 22 M 12,2 A 14,14 0 0 1 12,22 M 12,2 A 14,14 0 0 0 12,22";
    public const string ChevronUp = "M 6,15 L 12,9 L 18,15";
    public const string ChevronDown = "M 6,9 L 12,15 L 18,9";
    public const string ChevronLeft = "M 15,6 L 9,12 L 15,18";
    public const string ChevronRight = "M 9,6 L 15,12 L 9,18";
    public const string Plus = "M 12,5 V 19 M 5,12 H 19";
    public const string Refresh = "M 20,11 A 8,8 0 1 0 17.6,17.6 M 20,4 V 11 H 13";

    public const string PlayFilled = "M 7,5 L 19,12 L 7,19 Z";
    public const string PauseFilled = "M 6,5 H 10 V 19 H 6 Z M 14,5 H 18 V 19 H 14 Z";
    public const string PrevFilled = "M 6,6 H 8 V 18 H 6 Z M 18,6 L 9.5,12 L 18,18 Z";
    public const string NextFilled = "M 16,6 H 18 V 18 H 16 Z M 6,6 L 14.5,12 L 6,18 Z";

    public const string Pin = "M 12,17 V 22 M 7,4 H 17 L 15.5,11 L 18,14 H 6 L 8.5,11 Z";
    public const string SnapLeft = "M 5,4 H 19 A 2,2 0 0 1 21,6 V 18 A 2,2 0 0 1 19,20 H 5 A 2,2 0 0 1 3,18 V 6 A 2,2 0 0 1 5,4 Z M 11,4 V 20 M 6,9 H 8.5 M 6,13 H 8.5";
    public const string SnapRight = "M 5,4 H 19 A 2,2 0 0 1 21,6 V 18 A 2,2 0 0 1 19,20 H 5 A 2,2 0 0 1 3,18 V 6 A 2,2 0 0 1 5,4 Z M 13,4 V 20 M 15.5,9 H 18 M 15.5,13 H 18";
    public const string Maximize = "M 5,4 H 19 A 2,2 0 0 1 21,6 V 18 A 2,2 0 0 1 19,20 H 5 A 2,2 0 0 1 3,18 V 6 A 2,2 0 0 1 5,4 Z";
    public const string Close = "M 6,6 L 18,18 M 18,6 L 6,18";
    public const string Check = "M 5,13 L 9.5,17.5 L 19,7";
    public const string Bolt = "M 13,2 L 4,14 H 11 L 10,22 L 19,10 H 12 Z";
    public const string Zip = "M 6,3 H 18 A 2,2 0 0 1 20,5 V 19 A 2,2 0 0 1 18,21 H 6 A 2,2 0 0 1 4,19 V 5 A 2,2 0 0 1 6,3 Z M 12,3 V 21 M 10,7 H 12 M 12,10 H 14 M 10,13 H 12 M 12,16 H 14";
    public const string Key = "M 15,7 A 4,4 0 1 0 15,15 A 4,4 0 1 0 15,7 Z M 11.4,12.8 L 3,21 M 6,18 L 8.5,20.5 M 8.5,15.5 L 10.5,17.5";
    public const string Pen = "M 16.5,3.5 A 2.1,2.1 0 0 1 19.5,6.5 L 8,18 L 3.5,19.5 L 5,15 Z M 14,6 L 17,9";
    public const string Highlighter = "M 9,11 L 15,5 L 19,9 L 13,15 Z M 9,11 L 6,14 L 5,19 L 10,18 L 13,15 M 4,21 H 12";
    public const string ArrowDiag = "M 6,18 L 18,6 M 9,6 H 18 V 15";
    public const string Undo = "M 9,7 L 4,12 L 9,17 M 4,12 H 15 A 5,5 0 0 1 15,22 H 12";
    public const string TrayOverflow = "M 5,14 L 12,7 L 19,14 M 5,19 H 19";

    public static string FromLegacyGlyph(string? glyph) => glyph switch
    {
        "\uE721" => Search,
        "\uE77F" or "\uE8C8" => Clipboard,
        "\uE70B" => Note,
        "\uE8D2" => ScanText,
        "\uE790" => Pipette,
        "\uE7A8" => Crop,
        "\uE8B7" or "\uE8DA" => Folder,
        "\uE8A5" or "\uE7C3" => FileDoc,
        "\uE943" => Code,
        "\uEB9F" => ImageFrame,
        "\uE774" => Globe,
        "\uE718" => Pin,
        "\uE77A" => Unpin,
        "\uE713" => Settings,
        "\uE72E" => Lock,
        "\uE7E8" => Power,
        "\uE74D" => Trash,
        "\uE74E" => Save,
        "\uE8BB" or "\uE711" => Close,
        "\uE8A7" => ExternalWindow,
        "\uE769" => PauseOutline,
        "\uE768" => PlayOutline,
        "\uE823" => Timer,
        "\uE767" or "\uE994" or "\uE993" or "\uE7F5" => SpeakerHigh,
        "\uE74F" => SpeakerMute,
        "\uE706" => Sun,
        "\uE80A" => LayoutGrid,
        "\uE752" => Keyboard,
        _ => Sparkles
    };
}

public enum SvgCommandKind : byte
{
    MoveTo,
    LineTo,
    CubicTo,
    ArcTo,
    CloseFigure
}

/// <summary>
/// Normalized absolute-coordinate SVG path segment ready for Direct2D ID2D1GeometrySink replay.
/// </summary>
public readonly record struct SvgPathCommand(
    SvgCommandKind Kind,
    float X1 = 0,
    float Y1 = 0,
    float X2 = 0,
    float Y2 = 0,
    float X = 0,
    float Y = 0,
    float RotationDeg = 0,
    bool LargeArc = false,
    bool SweepClockwise = false);

/// <summary>
/// Pure zero-dependency SVG path-data parser supporting absolute and relative
/// M/L/H/V/C/Q/A/Z commands and normalizing everything into absolute segments for Direct2D.
/// </summary>
public static class SvgPathParser
{
    public static SvgPathCommand[] Parse(ReadOnlySpan<char> data)
    {
        var list = new List<SvgPathCommand>(24);
        int i = 0;
        char cmd = '\0';
        float curX = 0, curY = 0;
        float startX = 0, startY = 0;

        while (true)
        {
            SkipSeparators(data, ref i);
            if (i >= data.Length)
                break;

            char ch = data[i];
            if (IsCommandChar(ch))
            {
                cmd = ch;
                i++;
            }
            else if (cmd == '\0')
            {
                throw new FormatException($"Unexpected token '{ch}' at index {i} in SVG path.");
            }

            bool relative = char.IsLower(cmd);
            char upper = char.ToUpperInvariant(cmd);

            switch (upper)
            {
                case 'M':
                {
                    float x = ReadNumber(data, ref i);
                    float y = ReadNumber(data, ref i);
                    if (relative) { x += curX; y += curY; }
                    curX = startX = x;
                    curY = startY = y;
                    list.Add(new SvgPathCommand(SvgCommandKind.MoveTo, X: curX, Y: curY));
                    // Subsequent coordinate pairs after M/m are treated as implicit L/l
                    cmd = relative ? 'l' : 'L';
                    break;
                }
                case 'L':
                {
                    float x = ReadNumber(data, ref i);
                    float y = ReadNumber(data, ref i);
                    if (relative) { x += curX; y += curY; }
                    curX = x;
                    curY = y;
                    list.Add(new SvgPathCommand(SvgCommandKind.LineTo, X: curX, Y: curY));
                    break;
                }
                case 'H':
                {
                    float x = ReadNumber(data, ref i);
                    if (relative) x += curX;
                    curX = x;
                    list.Add(new SvgPathCommand(SvgCommandKind.LineTo, X: curX, Y: curY));
                    break;
                }
                case 'V':
                {
                    float y = ReadNumber(data, ref i);
                    if (relative) y += curY;
                    curY = y;
                    list.Add(new SvgPathCommand(SvgCommandKind.LineTo, X: curX, Y: curY));
                    break;
                }
                case 'C':
                {
                    float x1 = ReadNumber(data, ref i);
                    float y1 = ReadNumber(data, ref i);
                    float x2 = ReadNumber(data, ref i);
                    float y2 = ReadNumber(data, ref i);
                    float x = ReadNumber(data, ref i);
                    float y = ReadNumber(data, ref i);
                    if (relative)
                    {
                        x1 += curX; y1 += curY;
                        x2 += curX; y2 += curY;
                        x += curX; y += curY;
                    }
                    curX = x;
                    curY = y;
                    list.Add(new SvgPathCommand(SvgCommandKind.CubicTo, X1: x1, Y1: y1, X2: x2, Y2: y2, X: curX, Y: curY));
                    break;
                }
                case 'Q':
                {
                    float qx = ReadNumber(data, ref i);
                    float qy = ReadNumber(data, ref i);
                    float x = ReadNumber(data, ref i);
                    float y = ReadNumber(data, ref i);
                    if (relative)
                    {
                        qx += curX; qy += curY;
                        x += curX; y += curY;
                    }
                    // Elevate quadratic Bezier to exact cubic Bezier
                    float c1x = curX + (2f / 3f) * (qx - curX);
                    float c1y = curY + (2f / 3f) * (qy - curY);
                    float c2x = x + (2f / 3f) * (qx - x);
                    float c2y = y + (2f / 3f) * (qy - y);
                    curX = x;
                    curY = y;
                    list.Add(new SvgPathCommand(SvgCommandKind.CubicTo, X1: c1x, Y1: c1y, X2: c2x, Y2: c2y, X: curX, Y: curY));
                    break;
                }
                case 'A':
                {
                    float rx = MathF.Abs(ReadNumber(data, ref i));
                    float ry = MathF.Abs(ReadNumber(data, ref i));
                    float rot = ReadNumber(data, ref i);
                    bool largeArc = ReadFlag(data, ref i);
                    bool sweep = ReadFlag(data, ref i);
                    float x = ReadNumber(data, ref i);
                    float y = ReadNumber(data, ref i);
                    if (relative) { x += curX; y += curY; }
                    curX = x;
                    curY = y;
                    list.Add(new SvgPathCommand(
                        SvgCommandKind.ArcTo,
                        X1: rx,
                        Y1: ry,
                        X: curX,
                        Y: curY,
                        RotationDeg: rot,
                        LargeArc: largeArc,
                        SweepClockwise: sweep));
                    break;
                }
                case 'Z':
                {
                    curX = startX;
                    curY = startY;
                    list.Add(new SvgPathCommand(SvgCommandKind.CloseFigure));
                    cmd = '\0';
                    break;
                }
                default:
                    throw new FormatException($"Unsupported SVG path command '{cmd}' at index {i}.");
            }
        }

        return list.ToArray();
    }

    private static bool IsCommandChar(char c) =>
        c is 'M' or 'm' or 'L' or 'l' or 'H' or 'h' or 'V' or 'v' or 'C' or 'c' or 'Q' or 'q' or 'A' or 'a' or 'Z' or 'z';

    private static void SkipSeparators(ReadOnlySpan<char> s, ref int i)
    {
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ','))
            i++;
    }

    private static bool ReadFlag(ReadOnlySpan<char> s, ref int i)
    {
        SkipSeparators(s, ref i);
        if (i >= s.Length || (s[i] != '0' && s[i] != '1'))
            throw new FormatException($"Expected SVG arc flag '0' or '1' at index {i}.");
        bool flag = s[i] == '1';
        i++;
        return flag;
    }

    private static float ReadNumber(ReadOnlySpan<char> s, ref int i)
    {
        SkipSeparators(s, ref i);
        if (i >= s.Length)
            throw new FormatException($"Unexpected end of SVG path while reading number at index {i}.");

        int start = i;
        if (s[i] is '+' or '-')
            i++;

        bool seenDot = false;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsAsciiDigit(c))
            {
                i++;
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
                i++;
            }
            else if ((c is 'e' or 'E') && i > start)
            {
                i++;
                if (i < s.Length && s[i] is '+' or '-')
                    i++;
            }
            else
            {
                break;
            }
        }

        var token = s[start..i];
        if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value))
            throw new FormatException($"Invalid SVG number '{token.ToString()}' at index {start}.");
        return value;
    }
}
