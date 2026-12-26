using System.Buffers.Binary;
using System.Text;

namespace Cove.Core.Shell;

public enum TrayNotifyMessage : uint
{
    Add = 0,
    Modify = 1,
    Delete = 2,
    SetFocus = 3,
    SetVersion = 4
}

[Flags]
public enum TrayNotifyFlags : uint
{
    None = 0,
    Message = 0x00000001,
    Icon = 0x00000002,
    Tip = 0x00000004,
    State = 0x00000008,
    Info = 0x00000010,
    Guid = 0x00000020,
    ShowTip = 0x00000080
}

public sealed record ParsedTrayPacket(
    TrayNotifyMessage Message,
    uint OwnerHwnd32,
    uint IconId,
    TrayNotifyFlags Flags,
    uint CallbackMessage,
    uint IconHandle32,
    string Tooltip,
    uint State,
    uint StateMask,
    uint Version,
    Guid IconGuid);

/// <summary>
/// Pure, bounds-checked binary parser for Windows SHELLTRAYDATA + NOTIFYICONDATA32
/// WM_COPYDATA payloads sent by Shell_NotifyIconW. Never throws or panics on malformed bytes.
/// </summary>
public static class TrayIconPacketParser
{
    public const uint ShellTraySignature = 0x34753423;
    public const uint NisHidden = 0x00000001;

    // Offsets inside NOTIFYICONDATAW (32-bit wire layout used inside WM_COPYDATA even on x64):
    // 0:  cbSize (4)
    // 4:  hWnd (4)
    // 8:  uID (4)
    // 12: uFlags (4)
    // 16: uCallbackMessage (4)
    // 20: hIcon (4)
    // 24: szTip[128] WCHAR (256 bytes -> ends at 280)
    // 280: dwState (4)
    // 284: dwStateMask (4)
    // 288: szInfo[256] WCHAR (512 bytes -> ends at 800)
    // 800: uTimeoutOrVersion (4)
    // 804: szInfoTitle[64] WCHAR (128 bytes -> ends at 932)
    // 932: dwInfoFlags (4)
    // 936: guidItem (16 bytes -> ends at 952)
    private const int HeaderSize = 8; // dwSignature (4) + dwMessage (4)
    private const int MinNicSize = 24;

    public static bool TryParse(ReadOnlySpan<byte> payload, out ParsedTrayPacket packet)
    {
        packet = default!;
        if (payload.Length < HeaderSize + MinNicSize)
            return false;

        uint signature = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
        if (signature != ShellTraySignature)
            return false;

        uint rawMessage = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
        if (rawMessage > (uint)TrayNotifyMessage.SetVersion)
            return false;

        var nic = payload[HeaderSize..];
        uint cbSize = BinaryPrimitives.ReadUInt32LittleEndian(nic[0..4]);
        int effectiveLen = cbSize >= MinNicSize && cbSize <= (uint)nic.Length
            ? (int)cbSize
            : nic.Length;
        nic = nic[..effectiveLen];

        uint hwnd = BinaryPrimitives.ReadUInt32LittleEndian(nic[4..8]);
        uint uId = BinaryPrimitives.ReadUInt32LittleEndian(nic[8..12]);
        var flags = (TrayNotifyFlags)BinaryPrimitives.ReadUInt32LittleEndian(nic[12..16]);
        uint callbackMsg = BinaryPrimitives.ReadUInt32LittleEndian(nic[16..20]);
        uint hIcon = BinaryPrimitives.ReadUInt32LittleEndian(nic[20..24]);

        string tip = string.Empty;
        if (flags.HasFlag(TrayNotifyFlags.Tip) && nic.Length >= 26)
        {
            int tipBytes = Math.Min(256, nic.Length - 24);
            tip = ReadNullTerminatedUtf16(nic.Slice(24, tipBytes));
        }

        uint dwState = nic.Length >= 284 ? BinaryPrimitives.ReadUInt32LittleEndian(nic[280..284]) : 0;
        uint dwStateMask = nic.Length >= 288 ? BinaryPrimitives.ReadUInt32LittleEndian(nic[284..288]) : 0;
        uint version = nic.Length >= 804 ? BinaryPrimitives.ReadUInt32LittleEndian(nic[800..804]) : 0;

        Guid guid = Guid.Empty;
        if (flags.HasFlag(TrayNotifyFlags.Guid) && nic.Length >= 952)
            guid = new Guid(nic.Slice(936, 16));

        packet = new ParsedTrayPacket(
            (TrayNotifyMessage)rawMessage,
            hwnd,
            uId,
            flags,
            callbackMsg,
            hIcon,
            tip,
            dwState,
            dwStateMask,
            version,
            guid);
        return true;
    }

    public static string BuildStableKey(string processName, Guid iconGuid, uint iconId, nint ownerHwnd)
    {
        string proc = string.IsNullOrWhiteSpace(processName) ? "app" : processName.Trim().ToLowerInvariant();
        if (iconGuid != Guid.Empty)
            return $"{proc}:guid:{iconGuid:N}";
        if (iconId != 0)
            return $"{proc}:id:{iconId}";
        return $"{proc}:hwnd:{ownerHwnd}";
    }

    private static string ReadNullTerminatedUtf16(ReadOnlySpan<byte> bytes)
    {
        int evenLen = bytes.Length & ~1;
        int charLen = evenLen / 2;
        int end = charLen;
        for (int i = 0; i < charLen; i++)
        {
            if (bytes[i * 2] == 0 && bytes[i * 2 + 1] == 0)
            {
                end = i;
                break;
            }
        }
        return end <= 0 ? string.Empty : Encoding.Unicode.GetString(bytes[..(end * 2)]).Trim();
    }
}
