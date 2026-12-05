using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace StorageConnectionStabilityTest;

internal static class PowerObservation
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key,
        out uint type, [Out] byte[] buffer, ref uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid category, string instance,
        [Out] char[] paths, uint capacity, uint flags);

    internal static string DiskPath(string instance)
    {
        var paths = new char[32768];
        var category = NativeMethods.GUID_DEVINTERFACE_DISK;
        int rc = CM_Get_Device_Interface_ListW(ref category, instance, paths, (uint)paths.Length, 0);
        if (rc != 0) throw new InvalidOperationException($"Disk arabirimi sorgusu: CONFIGRET 0x{rc:X}.");
        int end = Array.IndexOf(paths, '\0');
        if (end <= 0) throw new InvalidOperationException("Windows disk arabirimi listesi boş.");
        return new string(paths, 0, end);
    }

    internal static string WindowsState(string instance)
    {
        int rc = CM_Locate_DevNodeW(out uint node, instance, 0);
        if (rc != 0) return $"Windows aygıt düğümü sorgusu: CONFIGRET 0x{rc:X}.";
        var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 32 };
        var data = new byte[128];
        uint size = (uint)data.Length;
        rc = CM_Get_DevNode_PropertyW(node, ref key, out uint type, data, ref size, 0);
        if (rc != 0) return $"Windows güç bilgisi sorgusu: CONFIGRET 0x{rc:X}.";
        if (size < 8 || type != 0x1003) return $"Windows güç bilgisi: tür 0x{type:X}, {size} bayt.";
        int state = BitConverter.ToInt32(data, 4);
        return state is >= 1 and <= 4 ? $"Windows son aygıt güç durumu: D{state - 1}"
            : $"Windows aygıt güç durumu kodu: {state}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiPassThrough
    {
        public ushort Length;
        public byte Status, Path, Target, Lun, CdbLength, SenseLength, Direction;
        public uint TransferLength, Timeout;
        public UIntPtr DataOffset;
        public uint SenseOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] Cdb;
    }

    internal static string Mode(byte status, byte count)
    {
        if (status == 0 || (status & 0xA9) != 0) return $"ATA status=0x{status:X2}";
        string mode = count switch { 0 => "Standby", 1 => "Standby Y", 0x80 => "Idle",
            0x81 => "Idle A", 0x82 => "Idle B", 0x83 => "Idle C", 0xff => "Active/Idle", _ => "Kod" };
        return $"ATA güç modu: {mode} (0x{count:X2})";
    }

    internal static string QuerySat(IntPtr handle)
    {
        int header = Marshal.SizeOf<ScsiPassThrough>();
        const byte senseLength = 64;
        int length = header + senseLength;
        var cdb = new byte[16];
        cdb[0] = 0x85; // ATA PASS-THROUGH (16)
        cdb[1] = 6;    // non-data
        cdb[2] = 0x20; // CK_COND: request output registers
        cdb[14] = 0xe5;
        var packet = new ScsiPassThrough { Length = (ushort)header, CdbLength = 16, Cdb = cdb,
            Direction = 2, Timeout = 5, SenseLength = senseLength, SenseOffset = (uint)header };
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.Copy(new byte[length], 0, buffer, length);
            Marshal.StructureToPtr(packet, buffer, false);
            if (!NativeMethods.DeviceIoControl(handle, 0x4D004, buffer, length, buffer, length, out int returned, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                return $"SAT sorgusu: Windows hata {error} ({new Win32Exception(error).Message})";
            }
            if (returned < header) return $"SAT yanıtı: {returned} bayt.";
            packet = Marshal.PtrToStructure<ScsiPassThrough>(buffer);
            int n = Math.Min(Math.Min(returned - header, senseLength), packet.SenseLength);
            var sense = new byte[n];
            Marshal.Copy(IntPtr.Add(buffer, header), sense, 0, n);
            if (packet.Status == 2 && n >= 8 && sense[0] == 0x72 && (sense[1] & 15) <= 1)
            {
                int end = Math.Min(n, 8 + sense[7]);
                for (int i = 8; i + 2 <= end; i += 2 + sense[i + 1])
                {
                    if (i + 2 + sense[i + 1] > end) break;
                    if (sense[i] == 9 && sense[i + 1] >= 12)
                        return Mode(sense[i + 13], sense[i + 5]);
                }
            }
            if (packet.Status == 2 && n >= 18 && sense[0] == 0xF0 && (sense[2] & 15) <= 1 &&
                sense[7] >= 10 && sense[12] == 0 && sense[13] == 0x1D)
                return Mode(sense[4], sense[6]);
            return $"SAT yanıtı: SCSI status=0x{packet.Status:X2}, sense={Convert.ToHexString(sense)}";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
