using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Linq;

namespace StorageConnectionStabilityTest;

public partial class MainWindow : Window
{
    private List<DiskInfo> Disks = new();
    private CancellationTokenSource? TestCancellation;
    private CancellationTokenSource? SleepMonitorCancellation;
    private HwndSource? WindowSource;

    private bool DeviceMonitoringEnabled = false;

    private readonly List<string> DeviceEvents = new();

    private IntPtr DeviceNotificationHandle = IntPtr.Zero;

    // Test edilen diskin bağlantı durumu
    private volatile bool TestedDiskDisconnected = false;

    private DateTime? TestedDiskDisconnectTime = null;

    private string TestedDiskDisconnectPath = "";

    private readonly object DisconnectSync = new();
    private readonly object MonitorSync = new();
    private DateTime? CurrentOfflineSince;
    private DateTime? systemSleepAt;
    private DateTime? lastSystemResumeAt;
    private bool systemSuspended;
    private bool querying;
    private string profile = "";
    private void ProfileChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        if (QueryPowerButton == null) return;
        bool ready = DiskGrid.SelectedItem is DiskInfo && MediaBox.SelectedIndex >= 0 && FormBox.SelectedIndex >= 0;
        bool monitoring = SleepMonitorCancellation != null;
        bool free = !monitoring && TestCancellation == null && !StopButton.IsEnabled && !querying;
        DiskGrid.IsEnabled = MediaBox.IsEnabled = FormBox.IsEnabled = RefreshButton.IsEnabled = free;
        StartButton.IsEnabled = ReadStartButton.IsEnabled = MonitorStartButton.IsEnabled = ready && free;
        QueryPowerButton.IsEnabled = ready && !querying && (free || monitoring && SampleBox.IsChecked != true);
        SampleBox.IsEnabled = free && MediaBox.SelectedIndex == 0;
        if (MediaBox.SelectedIndex != 0) SampleBox.IsChecked = false;
        if (ready) profile = $"{((ComboBoxItem)MediaBox.SelectedItem).Content} / {((ComboBoxItem)FormBox.SelectedItem).Content}";
        QueryPowerButton.Content = MediaBox.SelectedIndex == 1 ? "Windows güç durumunu sorgula" : "HDD güç modunu sorgula";
    }
    public MainWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);

        UpdateControls();
        LoadSystem();
        LoadDisks();

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        WindowInteropHelper helper =
            new WindowInteropHelper(this);

        IntPtr hwnd =
            helper.Handle;

        WindowSource =
            HwndSource.FromHwnd(hwnd);

        if (WindowSource != null)
        {
            WindowSource.AddHook(WndProc);
        }

        DeviceMonitoringEnabled = true;

        RegisterDiskDeviceNotification();

        if (DeviceNotificationHandle != IntPtr.Zero)
            StatusText.Text = "Hazır – Cihaz izleme aktif";
    }


    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(
        out uint pdnDevInst,
        string pDeviceID,
        uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(
        out uint pdnDevInst,
        uint dnDevInst,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(
        uint dnDevInst,
        StringBuilder buffer,
        int bufferLen,
        uint ulFlags);

    private void RegisterDiskDeviceNotification()
    {
        if (WindowSource == null)
            return;

        IntPtr hwnd =
            new WindowInteropHelper(this).Handle;

        int size =
            Marshal.SizeOf<NativeMethods.DEV_BROADCAST_DEVICEINTERFACE>();

        IntPtr filter =
            Marshal.AllocHGlobal(size);

        try
        {
            var data =
                new NativeMethods.DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = size,
                    dbcc_devicetype =
                        NativeMethods.DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_reserved = 0,
                    dbcc_classguid =
                        NativeMethods.GUID_DEVINTERFACE_DISK
                };

            Marshal.StructureToPtr(
                data,
                filter,
                false);

            DeviceNotificationHandle =
                NativeMethods.RegisterDeviceNotification(
                    hwnd,
                    filter,
                    4); // DEVICE_NOTIFY_ALL_INTERFACE_CLASSES

            if (DeviceNotificationHandle == IntPtr.Zero)
            {
                int error =
                    Marshal.GetLastWin32Error();

                StatusText.Text =
                    $"Disk izleme başlatılamadı. Hata: {error}";
            }
        }
        finally
        {
            Marshal.FreeHGlobal(filter);
        }
    }


    private List<string> GetPnpDeviceChain(string deviceInstanceId)
    {
        var chain = new List<string>();

        if (string.IsNullOrWhiteSpace(deviceInstanceId))
            return chain;

        int result = CM_Locate_DevNodeW(
            out uint devInst,
            deviceInstanceId,
            0);

        if (result != 0)
        {
            chain.Add($"PnP cihazı bulunamadı: {result}");
            return chain;
        }

        for (int i = 0; i < 20; i++)
        {
            var buffer = new StringBuilder(512);

            result = CM_Get_Device_IDW(
                devInst,
                buffer,
                buffer.Capacity,
                0);

            if (result != 0)
                break;

            string instanceId = buffer.ToString();
            chain.Add(instanceId);

            if (instanceId.StartsWith(
                "USB\\",
                StringComparison.OrdinalIgnoreCase))
            {
                // USB üst aygıtına ulaşıldı.
                break;
            }

            result = CM_Get_Parent(
                out uint parentDevInst,
                devInst,
                0);

            if (result != 0)
                break;

            devInst = parentDevInst;
        }

        return chain;
    }


    private void TestPnpDeviceChain(string deviceInstanceId)
    {
        var chain = GetPnpDeviceChain(deviceInstanceId);

        string message = chain.Count > 0
            ? string.Join(Environment.NewLine + "↓" + Environment.NewLine, chain)
            : "PnP cihaz zinciri bulunamadı.";

        MessageBox.Show(
            message,
            "PnP Cihaz Zinciri",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        SleepMonitorCancellation?.Cancel();
        if (DeviceNotificationHandle != IntPtr.Zero)
        {
            NativeMethods.UnregisterDeviceNotification(
                DeviceNotificationHandle);

            DeviceNotificationHandle = IntPtr.Zero;
        }

        if (WindowSource != null)
        {
            WindowSource.RemoveHook(WndProc);
            WindowSource = null;
        }

        DeviceMonitoringEnabled = false;
    }

    private IntPtr WndProc(
    IntPtr hwnd,
    int msg,
    IntPtr wParam,
    IntPtr lParam,
    ref bool handled)
    {
        const int WM_DEVICECHANGE = 0x0219;
        const int WM_POWERBROADCAST = 0x0218;
        const int PBT_APMSUSPEND = 0x0004;
        const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        const int PBT_APMRESUMESUSPEND = 0x0007;

        const int DBT_DEVICEARRIVAL = 0x8000;
        const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        if (msg == WM_POWERBROADCAST)
        {
            int powerEvent = wParam.ToInt32();
            if (powerEvent == PBT_APMSUSPEND)
            {
                systemSuspended = true;
                systemSleepAt = DateTime.Now;
                lastSystemResumeAt = null;
                if (SleepMonitorCancellation != null)
                    RegisterDeviceEvent("Windows sistem uykuya geçiyor");
            }
            else if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
            {
                if (systemSuspended || lastSystemResumeAt == null)
                {
                    lastSystemResumeAt = DateTime.Now;
                    string duration = systemSleepAt is DateTime since
                        ? $"\r\nUyku ve uyanış bildirimleri arası: {FormatDuration(lastSystemResumeAt.Value - since)}"
                        : "";
                    if (SleepMonitorCancellation != null)
                        RegisterDeviceEvent("Windows sistem uykudan çıktı" + duration);
                }
                systemSuspended = false;
                systemSleepAt = null;
            }
            return IntPtr.Zero;
        }

        if (msg != WM_DEVICECHANGE)
            return IntPtr.Zero;

        int eventCode =
            wParam.ToInt32();

        // Sadece gerçek cihaz ekleme / çıkarma
        // olaylarını değerlendiriyoruz.
        if (eventCode != DBT_DEVICEARRIVAL &&
            eventCode != DBT_DEVICEREMOVECOMPLETE)
        {
            return IntPtr.Zero;
        }

        string devicePath =
            GetDeviceInterfacePath(lParam);

        if (string.IsNullOrWhiteSpace(devicePath))
            return IntPtr.Zero;

        if (DiskGrid.SelectedItem is not DiskInfo selected) return IntPtr.Zero;
        bool diskEvent = devicePath.Contains(NativeMethods.GUID_DEVINTERFACE_DISK.ToString("B"), StringComparison.OrdinalIgnoreCase)
            && MatchesInstance(devicePath, selected.PNPDeviceID);
        bool usbEvent = devicePath.Contains("{a5dcbf10-6530-11d2-901f-00c04fb951ed}", StringComparison.OrdinalIgnoreCase)
            && MatchesInstance(devicePath, selected.UsbParentDeviceId);
        if (!diskEvent && !(usbEvent && SleepMonitorCancellation != null)) return IntPtr.Zero;
        bool arrived = eventCode == DBT_DEVICEARRIVAL;
        string message = $"{(usbEvent ? "USB aygıtı" : "Disk arabirimi")} {(arrived ? "eklendi" : "kaldırıldı")}\r\n{devicePath}";
        bool powerTransition = systemSuspended ||
            lastSystemResumeAt is DateTime resumed && DateTime.Now - resumed < TimeSpan.FromMinutes(1);
        if (powerTransition)
            message += "\r\nWindows uyku/uyanış geçişi sırasında";
        if (diskEvent && SleepMonitorCancellation != null)
        {
            if (!arrived) CurrentOfflineSince ??= DateTime.Now;
            else if (CurrentOfflineSince is DateTime since)
            {
                message += $"\r\nİki bildirim arası: {FormatDuration(DateTime.Now - since)}";
                CurrentOfflineSince = null;
            }
        }

        // Test sırasında seçilen disk çıkarıldıysa
        // gerçek bağlantı kesintisi olarak kaydet.
        if (eventCode == DBT_DEVICEREMOVECOMPLETE &&
            TestCancellation != null && !powerTransition)
        {
            lock (DisconnectSync)
            {
                TestedDiskDisconnected = true;

                TestedDiskDisconnectTime =
                    DateTime.Now;

                TestedDiskDisconnectPath =
                    devicePath;
            }

            message +=
                "\r\n\r\n" +
                "!!! TEST SIRASINDA BAĞLANTI KESİNTİSİ ALGILANDI !!!";
        }

        RegisterDeviceEvent(message);

        return IntPtr.Zero;
    }

    private string GetDeviceInterfacePath(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
            return "";

        try
        {
            int size =
                Marshal.ReadInt32(lParam, 0);

            int deviceType =
                Marshal.ReadInt32(lParam, 4);

            const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;

            if (deviceType != DBT_DEVTYP_DEVICEINTERFACE)
                return "";

            const int nameOffset = 28;

            if (size <= nameOffset)
                return "";

            IntPtr namePtr =
                IntPtr.Add(lParam, nameOffset);

            int maxChars =
                (size - nameOffset) / 2;

            return Marshal.PtrToStringUni(
                       namePtr,
                       maxChars)?
                   .TrimEnd('\0')
                   ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool MatchesInstance(string devicePath, string instance)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return false;

        if (string.IsNullOrWhiteSpace(instance))
            return false;

        string path =
            devicePath.Trim();

        const string prefix = @"\\?\";

        if (path.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase))
        {
            path = path.Substring(prefix.Length);
        }

        int guidPosition =
            path.IndexOf(
                "#{",
                StringComparison.OrdinalIgnoreCase);

        if (guidPosition >= 0)
        {
            path =
                path.Substring(
                    0,
                    guidPosition);
        }

        path =
            path.Replace(
                '#',
                '\\');

        return string.Equals(path, instance, StringComparison.OrdinalIgnoreCase);
    }

    private void RegisterDeviceEvent(string message)
    {
        if (!DeviceMonitoringEnabled)
            return;

        string eventText =
            $"{DateTime.Now:dd.MM.yyyy HH:mm:ss.fff} - {message}";

        DeviceEvents.Add(eventText);

        Dispatcher.Invoke(() =>
        {
            StatusText.Text = message;
            MonitorLogBox.Text =
                "CANLI CİHAZ OLAYI\r\n" +
                "=================\r\n\r\n" +
                string.Join("\r\n", DeviceEvents);
            MonitorLogBox.ScrollToEnd();
        });
    }

    // ---------------------------------------------------------
    // WINDOWS / SİSTEM BİLGİSİ
    // ---------------------------------------------------------

    private void LoadSystem()
    {
        OsText.Text =
            $"İşletim Sistemi: {Environment.OSVersion}   |   " +
            $"64-bit: {Environment.Is64BitOperatingSystem}   |   " +
            $"Bilgisayar: {Environment.MachineName}";
    }


    // ---------------------------------------------------------
    // DİSKLERİ LİSTELE
    // ---------------------------------------------------------

    private void LoadDisks()
    {
        Disks.Clear();

        try
        {
            using var searcher =
                new ManagementObjectSearcher(
                    "SELECT * FROM Win32_DiskDrive");

            foreach (ManagementObject disk in searcher.Get())
            {
                var info = new DiskInfo
                {
                    DeviceId = disk["DeviceID"]?.ToString() ?? "",
                    Model = disk["Model"]?.ToString() ?? "",
                    InterfaceType = disk["InterfaceType"]?.ToString() ?? "",
                    PNPDeviceID = disk["PNPDeviceID"]?.ToString() ?? "",
                    SerialNumber = CleanSerialNumber(disk["SerialNumber"]?.ToString())
                };

                if (long.TryParse(
                    disk["Size"]?.ToString(),
                    out long size))
                {
                    info.SizeBytes = size;
                    info.SizeText = FormatSize(size);
                }

                info.DiskNumber = GetDiskNumber(info.DeviceId);

                info.VidPid = ExtractVidPid(info.PNPDeviceID);

                GetUsbDeviceInfo(
                    info.PNPDeviceID,
                    out string deviceName,
                    out string manufacturer,
                    out string service);

                info.DeviceName = deviceName;
                info.Manufacturer = manufacturer;
                info.Service = service;


                GetUsbParentInfo(
                    info.PNPDeviceID,
                    out string usbParentDeviceId,
                    out string usbParentName,
                    out string usbParentManufacturer,
                    out string usbParentHardwareId,
                    out string usbParentClass,
                    out string usbParentService,
                    out string usbParentVidPid,
                    out string usbParentChain);

                info.UsbParentDeviceId = usbParentDeviceId;
                info.UsbParentName = usbParentName;
                info.UsbParentManufacturer = usbParentManufacturer;
                info.UsbParentHardwareId = usbParentHardwareId;
                info.UsbParentClass = usbParentClass;
                info.UsbParentService = usbParentService;
                info.UsbParentVidPid = usbParentVidPid;
                info.UsbParentChain = usbParentChain;


                info.DriveLetter = GetDriveLetters(info.DeviceId);

                Disks.Add(info);
            }

            DiskGrid.ItemsSource = null;
            DiskGrid.ItemsSource = Disks;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Disk bilgileri alınırken hata oluştu:\n\n" +
                ex.Message,
                "Hata",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }


    private static string CleanSerialNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "Bildirilmiyor";

        // Kontrol karakterlerini ve görünmeyen karakterleri temizle.
        string cleaned = new string(
            value.Where(c => !char.IsControl(c)).ToArray()).Trim();

        if (string.IsNullOrWhiteSpace(cleaned))
            return "Bildirilmiyor";

        // Bazı USB köprüleri seri numarasını hatalı veya anlamsız döndürebilir.
        // Yalnızca rakam, harf ve yaygın ayırıcılar kaldığında anlamlı kabul et.
        bool hasMeaningfulCharacter = cleaned.Any(char.IsLetterOrDigit);

        // Yalnızca sıfırlardan oluşan değerleri geçersiz kabul et.
        bool onlyZeros = cleaned.All(c => c == '0');

        return hasMeaningfulCharacter && !onlyZeros
            ? cleaned
            : "Bildirilmiyor";
    }

    // ---------------------------------------------------------
    // DİSK NUMARASI
    // ---------------------------------------------------------

    private int GetDiskNumber(string deviceId)
    {
        Match m = Regex.Match(
            deviceId,
            @"PHYSICALDRIVE(\d+)",
            RegexOptions.IgnoreCase);

        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out int number))
        {
            return number;
        }

        return -1;
    }


    // ---------------------------------------------------------
    // DİSK -> PARTITION -> DRIVE LETTER
    // ---------------------------------------------------------

    private string GetDriveLetters(string diskDeviceId)
    {
        var result = new List<string>();

        try
        {
            // Önce fiziksel diskin numarasını bul.
            Match match = Regex.Match(
                diskDeviceId,
                @"PHYSICALDRIVE(\d+)",
                RegexOptions.IgnoreCase);

            if (!match.Success ||
                !int.TryParse(match.Groups[1].Value, out int diskNumber))
            {
                return "";
            }

            // Windows'taki tüm Logical Diskleri dolaş.
            using var logicalSearcher =
                new ManagementObjectSearcher(
                    "SELECT DeviceID, VolumeName, DriveType " +
                    "FROM Win32_LogicalDisk");

            foreach (ManagementObject logicalDisk
                     in logicalSearcher.Get())
            {
                string drive =
                    logicalDisk["DeviceID"]?.ToString() ?? "";

                if (string.IsNullOrWhiteSpace(drive))
                    continue;

                // Bu sürücü harfinin bağlı olduğu partition'ı bul.
                string escapedDrive =
                    drive.Replace("\\", "\\\\");

                string partitionQuery =
                    $"ASSOCIATORS OF " +
                    $"{{Win32_LogicalDisk.DeviceID='{escapedDrive}'}} " +
                    "WHERE AssocClass=Win32_LogicalDiskToPartition";

                using var partitionSearcher =
                    new ManagementObjectSearcher(partitionQuery);

                foreach (ManagementObject partition
                         in partitionSearcher.Get())
                {
                    string partitionDevice =
                        partition["DeviceID"]?.ToString() ?? "";

                    if (string.IsNullOrWhiteSpace(partitionDevice))
                        continue;

                    // Partition'ın hangi fiziksel diske bağlı olduğunu bul.
                    string escapedPartition =
                        partitionDevice.Replace("\\", "\\\\");

                    string diskQuery =
                        $"ASSOCIATORS OF " +
                        $"{{Win32_DiskPartition.DeviceID='{escapedPartition}'}} " +
                        "WHERE AssocClass=Win32_DiskDriveToDiskPartition";

                    using var diskSearcher =
                        new ManagementObjectSearcher(diskQuery);

                    foreach (ManagementObject physicalDisk
                             in diskSearcher.Get())
                    {
                        string physicalDevice =
                            physicalDisk["DeviceID"]?.ToString() ?? "";

                        if (string.IsNullOrWhiteSpace(physicalDevice))
                            continue;

                        Match diskMatch = Regex.Match(
                            physicalDevice,
                            @"PHYSICALDRIVE(\d+)",
                            RegexOptions.IgnoreCase);

                        if (!diskMatch.Success)
                            continue;

                        if (!int.TryParse(
                            diskMatch.Groups[1].Value,
                            out int foundDiskNumber))
                            continue;

                        if (foundDiskNumber == diskNumber)
                        {
                            result.Add(drive);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // WMI ilişkilendirmesi okunamazsa boş bırakılır.
        }

        return string.Join(", ", result);
    }


    // ---------------------------------------------------------
    // USB VID / PID
    // ---------------------------------------------------------

    private string ExtractVidPid(string pnp)
    {
        if (string.IsNullOrWhiteSpace(pnp))
            return "-";

        Match vid =
            Regex.Match(
                pnp,
                @"VID_([0-9A-F]{4})",
                RegexOptions.IgnoreCase);

        Match pid =
            Regex.Match(
                pnp,
                @"PID_([0-9A-F]{4})",
                RegexOptions.IgnoreCase);

        if (vid.Success && pid.Success)
        {
            return
                $"VID_{vid.Groups[1].Value.ToUpper()} / " +
                $"PID_{pid.Groups[1].Value.ToUpper()}";
        }

        return "-";
    }


    // ---------------------------------------------------------
    // WINDOWS PNP CİHAZ BİLGİSİ
    // ---------------------------------------------------------


    private void GetUsbParentInfo(
        string startPnpDeviceId,
        out string parentDeviceId,
        out string parentName,
        out string parentManufacturer,
        out string parentHardwareId,
        out string parentClass,
        out string parentService,
        out string parentVidPid,
        out string parentChain)
    {
        parentDeviceId = "-";
        parentName = "-";
        parentManufacturer = "-";
        parentHardwareId = "-";
        parentClass = "-";
        parentService = "-";
        parentVidPid = "-";
        parentChain = "-";

        if (string.IsNullOrWhiteSpace(startPnpDeviceId))
            return;

        try
        {
            // Windows'un gerçek PnP ağacından cihaz zincirini al.
            List<string> chain =
                GetPnpDeviceChain(startPnpDeviceId);

            if (chain.Count > 0)
            {
                parentChain =
                    string.Join(Environment.NewLine, chain);
            }

            // Zincirdeki USB üst aygıtını bul.
            string usbId = chain.FirstOrDefault(
                id => id.StartsWith(
                    @"USB\",
                    StringComparison.OrdinalIgnoreCase)) ?? "";

            if (string.IsNullOrWhiteSpace(usbId))
                return;

            parentDeviceId = usbId;
            parentVidPid = ExtractVidPid(usbId);

            // USB üst aygıtının Windows tarafından bildirilen
            // adını ve diğer özelliklerini bul.
            using var searcher =
                new ManagementObjectSearcher(
                    "SELECT PNPDeviceID, Name, Manufacturer, " +
                    "HardwareID, PNPClass, Service " +
                    "FROM Win32_PnPEntity");

            foreach (ManagementObject obj in searcher.Get())
            {
                string currentId =
                    obj["PNPDeviceID"]?.ToString() ?? "";

                if (!string.Equals(
                    currentId,
                    usbId,
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                parentName =
                    obj["Name"]?.ToString() ?? "-";

                parentManufacturer =
                    obj["Manufacturer"]?.ToString() ?? "-";

                parentClass =
                    obj["PNPClass"]?.ToString() ?? "-";

                parentService =
                    obj["Service"]?.ToString() ?? "-";

                if (obj["HardwareID"] is Array hardwareIds)
                {
                    var ids = new List<string>();

                    foreach (object item in hardwareIds)
                    {
                        if (item != null)
                            ids.Add(item.ToString() ?? "");
                    }

                    parentHardwareId =
                        ids.Count > 0
                            ? string.Join(" ; ", ids)
                            : "-";
                }

                break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                "GetUsbParentInfo HATASI: " + ex);
        }
    }

    private void GetUsbDeviceInfo(
        string pnpDeviceId,
        out string deviceName,
        out string manufacturer,
        out string service)
    {
        deviceName = "-";
        manufacturer = "-";
        service = "-";

        if (string.IsNullOrWhiteSpace(pnpDeviceId))
            return;

        try
        {
            string escaped =
                pnpDeviceId.Replace("\\", "\\\\")
                           .Replace("'", "\\'");

            using var searcher =
                new ManagementObjectSearcher(
                    $"SELECT Name, Manufacturer, Service " +
                    $"FROM Win32_PnPEntity " +
                    $"WHERE PNPDeviceID='{escaped}'");

            foreach (ManagementObject obj in searcher.Get())
            {
                deviceName =
                    obj["Name"]?.ToString() ?? "-";

                manufacturer =
                    obj["Manufacturer"]?.ToString() ?? "-";

                service =
                    obj["Service"]?.ToString() ?? "-";

                break;
            }
        }
        catch
        {
        }
    }


    private string FindSuitableTestDrive(
    DiskInfo disk,
    long targetBytes)
    {
        if (string.IsNullOrWhiteSpace(disk.DriveLetter))
            return "";

        var candidates = new List<(string Drive, long FreeSpace)>();

        foreach (string driveLetter in disk.DriveLetter.Split(','))
        {
            string drive = driveLetter.Trim();

            if (string.IsNullOrWhiteSpace(drive))
                continue;

            try
            {
                var driveInfo = new DriveInfo(drive);

                if (!driveInfo.IsReady)
                    continue;

                if (driveInfo.AvailableFreeSpace >= targetBytes)
                {
                    candidates.Add(
                        (drive, driveInfo.AvailableFreeSpace));
                }
            }
            catch
            {
                // Okunamayan bölüm değerlendirme dışı bırakılır.
            }
        }

        // Test dosyasını sığdırabilecek bölümler arasından
        // en fazla boş alana sahip olanı seç.
        return candidates
            .OrderByDescending(x => x.FreeSpace)
            .Select(x => x.Drive)
            .FirstOrDefault() ?? "";
    }


    // ---------------------------------------------------------
    // DİSK SEÇİMİ
    // ---------------------------------------------------------

    private void DiskGrid_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        MediaBox.SelectedIndex = FormBox.SelectedIndex = -1;
        UpdateControls();
        if (DiskGrid.SelectedItem is not DiskInfo d)
            return;

        DetailBox.Text =
$@"MODEL
{d.Model}

Kapasite
{d.SizeText}

Windows Disk
PhysicalDrive{d.DiskNumber}

Sürücü
{d.DriveLetter}

Arayüz
{d.InterfaceType}

USB / PNP
{d.PNPDeviceID}

VID / PID
{d.VidPid}

Windows Cihaz Adı
{d.DeviceName}

Üretici
{d.Manufacturer}

Windows Service
{d.Service}

Seri No
{d.SerialNumber}

USB PARENT CİHAZ
{d.UsbParentName}

USB PARENT ÜRETİCİ
{d.UsbParentManufacturer}

USB PARENT VID / PID
{d.UsbParentVidPid}

USB PARENT HARDWARE ID
{d.UsbParentHardwareId}

USB PARENT SINIFI
{d.UsbParentClass}

USB PARENT WINDOWS SERVICE
{d.UsbParentService}

USB PARENT PNP DEVICE ID
{d.UsbParentDeviceId}

PNP CİHAZ ZİNCİRİ
{d.UsbParentChain}

NOT:
Kontrolcü/bridge çipi Windows tarafından doğrudan
tanımlanabiliyorsa cihaz adı ve PNP bilgisi üzerinden
rapora alınacaktır. Windows tarafından çip modeli
açıkça bildirilmezse tahmin yapılmayacaktır.";
    }

    private async void MonitorStartButton_Click(object sender, RoutedEventArgs e)
    {
        if (DiskGrid.SelectedItem is not DiskInfo disk)
        {
            MessageBox.Show("Önce izlenecek diski seçin.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (TestCancellation != null || SleepMonitorCancellation != null) return;

        bool sampleAta = SampleBox.IsChecked == true && MediaBox.SelectedIndex == 0;
        profile = $"{((ComboBoxItem)MediaBox.SelectedItem).Content} / {((ComboBoxItem)FormBox.SelectedItem).Content}";
        DeviceEvents.Clear();
        MonitorLogBox.Clear();
        lock (MonitorSync)
        {
            CurrentOfflineSince = null;
        }
        systemSuspended = false;
        systemSleepAt = null;
        lastSystemResumeAt = null;
        SleepMonitorCancellation = new CancellationTokenSource();
        UpdateControls();
        MonitorStartButton.IsEnabled = false;
        MonitorStopButton.IsEnabled = true;
        StartButton.IsEnabled = false;
        ReadStartButton.IsEnabled = false;
        var elapsed = Stopwatch.StartNew();
        RegisterDeviceEvent($"İzleme başladı\r\n{disk.Model} — PhysicalDrive{disk.DiskNumber} — {profile}");
        if (DeviceNotificationHandle == IntPtr.Zero)
            RegisterDeviceEvent("Windows aygıt bildirim kaydı açılamadı.");
        try
        {
            var token = SleepMonitorCancellation.Token;
            string? previous = null, previousAta = null;
            while (!token.IsCancellationRequested)
            {
                if (systemSuspended)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    continue;
                }
                string state = PowerObservation.WindowsState(disk.PNPDeviceID);
                if (state != previous) RegisterDeviceEvent(state);
                previous = state;
                if (sampleAta && CurrentOfflineSince == null)
                {
                    string result;
                    try { result = await Task.Run(() => QueryAtaPowerMode(disk)); }
                    catch (InvalidOperationException ex) { result = ex.Message; }
                    token.ThrowIfCancellationRequested();
                    if (result != previousAta)
                        RegisterDeviceEvent($"{result} | İzleme başlangıcından geçen: {FormatDuration(elapsed.Elapsed)}");
                    previousAta = result;
                }
                else previousAta = null;
                await Task.Delay(TimeSpan.FromSeconds(15), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            RegisterDeviceEvent($"İZLEME HATASI\r\n{ex.GetType().Name}: {ex.Message}");
            StatusText.Text = "İzleme hatası oluştu.";
        }
        finally
        {
            SleepMonitorCancellation?.Dispose();
            SleepMonitorCancellation = null;
            MonitorStartButton.IsEnabled = true;
            MonitorStopButton.IsEnabled = false;
            StartButton.IsEnabled = true;
            ReadStartButton.IsEnabled = true;
            UpdateControls();
            if (StatusText.Text != "İzleme hatası oluştu.")
            {
                StatusText.Text = "Uyku izleme durduruldu.";
                RegisterDeviceEvent("İzleme durduruldu");
            }
            SaveReport(string.Join(Environment.NewLine, DeviceEvents));
            MonitorLogBox.AppendText(Environment.NewLine + StatusText.Text);
        }
    }

    private void MonitorStopButton_Click(object sender, RoutedEventArgs e) => SleepMonitorCancellation?.Cancel();

    private static string FormatDuration(TimeSpan duration) =>
        duration < TimeSpan.Zero ? "belirsiz" : $"{(int)duration.TotalMinutes} dk {duration.Seconds} sn";

    private async void QueryPowerButton_Click(object sender, RoutedEventArgs e)
    {
        if (DiskGrid.SelectedItem is not DiskInfo disk)
        {
            MessageBox.Show("Önce sorgulanacak diski seçin.", "Disk seçilmedi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        MessageBoxResult answer = MessageBox.Show(
            $"{disk.Model} için güç durumu bir kez sorgulansın mı?",
            "Motor durumunu sorgula",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        bool mechanical = MediaBox.SelectedIndex == 0;
        querying = true;
        UpdateControls();
        StatusText.Text = "Güç durumu sorgulanıyor...";
        try
        {
            string result = await Task.Run(() => mechanical ? QueryAtaPowerMode(disk) : PowerObservation.WindowsState(disk.PNPDeviceID));
            RegisterDeviceEvent($"Güç durumu sorgusu\r\nDisk: {disk.Model} — PhysicalDrive{disk.DiskNumber}\r\nSonuç: {result}");
            StatusText.Text = result;
        }
        catch (Exception ex)
        {
            string result = $"Sorgu başarısız: {ex.GetType().Name}: {ex.Message}";
            RegisterDeviceEvent($"Güç durumu sorgusu\r\nDisk: {disk.Model}\r\nSonuç: {result}");
            StatusText.Text = result;
        }
        finally
        {
            querying = false;
            UpdateControls();
        }
    }

    private static string QueryAtaPowerMode(DiskInfo disk)
    {
        string path = PowerObservation.DiskPath(disk.PNPDeviceID);
        IntPtr handle = NativeMethods.CreateFile(
            path,
            0xC0000000, // GENERIC_READ | GENERIC_WRITE, required by ATA pass-through
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            3, // OPEN_EXISTING
            0,
            IntPtr.Zero);
        if (handle == NativeMethods.INVALID_HANDLE_VALUE)
        {
            int error = Marshal.GetLastWin32Error();
            return $"Disk arabirimi açılamadı. Windows hata {error}: {new System.ComponentModel.Win32Exception(error).Message}";
        }

        try
        {
            var command = new NativeMethods.ATA_PASS_THROUGH_EX
            {
                Length = (ushort)Marshal.SizeOf<NativeMethods.ATA_PASS_THROUGH_EX>(),
                AtaFlags = 0,
                TimeOutValue = 5,
                PreviousTaskFile = new byte[8],
                CurrentTaskFile = new byte[8]
            };
            command.CurrentTaskFile[6] = 0xE5; // CHECK POWER MODE (non-data)

            int size = Marshal.SizeOf<NativeMethods.ATA_PASS_THROUGH_EX>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(command, buffer, false);
                bool ok = NativeMethods.DeviceIoControl(
                    handle,
                    NativeMethods.IOCTL_ATA_PASS_THROUGH,
                    buffer,
                    size,
                    buffer,
                    size,
                    out int returned,
                    IntPtr.Zero);
                if (!ok)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error is 1 or 50 or 87) return PowerObservation.QuerySat(handle);
                    return $"ATA pass-through başarısız. Windows hata {error}: {new System.ComponentModel.Win32Exception(error).Message}";
                }

                if (returned < size) return $"ATA yanıtı: {returned} bayt.";
                command = Marshal.PtrToStructure<NativeMethods.ATA_PASS_THROUGH_EX>(buffer);
                byte status = command.CurrentTaskFile[6];
                byte errorRegister = command.CurrentTaskFile[0];
                byte sectorCount = command.CurrentTaskFile[1];

                if ((status & 0x01) != 0)
                    return $"ATA hata biti: status=0x{status:X2}, error=0x{errorRegister:X2}";

                return PowerObservation.Mode(status, sectorCount);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { NativeMethods.CloseHandle(handle); }
    }

    // ---------------------------------------------------------
    // YAZMA TESTİ
    // ---------------------------------------------------------


    private async void StartButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (DiskGrid.SelectedItem is not DiskInfo disk)
        {
            MessageBox.Show(
                "Önce test yapılacak depolama birimini seçin.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        if (string.IsNullOrWhiteSpace(disk.DriveLetter))
        {
            MessageBox.Show(
                "Seçilen fiziksel diske bağlı bir sürücü harfi bulunamadı.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Test miktarını kontrol et
        if (!double.TryParse(
            SizeBox.Text.Replace(',', '.'),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double gb) ||
            gb <= 0)
        {
            MessageBox.Show(
                "Geçerli bir test miktarı girin.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Test miktarını byte cinsinden hesapla
        long targetBytes =
            (long)(gb * 1024 * 1024 * 1024);

        // Fiziksel diske bağlı bölümler arasından
        // yeterli boş alanı olan bölümü seç
        string drive = FindSuitableTestDrive(
            disk,
            targetBytes);

        if (string.IsNullOrWhiteSpace(drive))
        {
            MessageBox.Show(
                "Seçilen fiziksel diske bağlı bölümlerde " +
                "test için yeterli boş alan bulunamadı.\n\n" +
                $"Gerekli alan: {FormatSize(targetBytes)}\n\n" +
                $"Disk üzerindeki bölümler: {disk.DriveLetter}",
                "Yetersiz Alan",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Seçilen sürücünün hazır olup olmadığını kontrol et
        try
        {
            var driveInfo = new DriveInfo(drive);

            if (!driveInfo.IsReady)
            {
                MessageBox.Show(
                    "Seçilen sürücü hazır değil.",
                    "Hata",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "Disk Bilgisi Hatası",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            return;
        }

        // Test hazırlıkları
        SetTestRunning(true);

        DeviceEvents.Clear();

        lock (DisconnectSync)
        {
            TestedDiskDisconnected = false;
            TestedDiskDisconnectTime = null;
            TestedDiskDisconnectPath = "";
        }

        StatusText.Text = "Test başlatılıyor...";

        TestCancellation =
            new CancellationTokenSource();

        try
        {
            await Task.Run(() =>
                RunWriteTestAsync(
                    disk,
                    drive,
                    targetBytes,
                    TestCancellation.Token));
        }
        finally
        {
            TestCancellation.Dispose();
            TestCancellation = null;

            SetTestRunning(false);
        }
    }


    // ---------------------------------------------------------
    // SÜREKLİ OKUMA TESTİ - v0.4.0-alpha
    // ---------------------------------------------------------

    private async void ReadStartButton_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (DiskGrid.SelectedItem is not DiskInfo disk)
        {
            MessageBox.Show(
                "Önce test yapılacak depolama birimini seçin.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        if (string.IsNullOrWhiteSpace(disk.DriveLetter))
        {
            MessageBox.Show(
                "Seçilen fiziksel diske bağlı bir sürücü harfi bulunamadı.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Test dosyası boyutunu kontrol et
        if (!double.TryParse(
            ReadSizeBox.Text.Replace(',', '.'),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double gb) ||
            gb <= 0 || gb > 1024)
        {
            MessageBox.Show(
                "Okuma dosyası için 0'dan büyük ve en fazla 1024 GB bir değer girin.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Test süresini kontrol et
        if (!int.TryParse(ReadDurationBox.Text, out int minutes) ||
            minutes < 1 || minutes > 1440)
        {
            MessageBox.Show(
                "Test süresini 1 ile 1440 dakika arasında girin.",
                "Uyarı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Test dosyası boyutunu byte cinsinden hesapla
        long targetBytes =
            (long)(gb * 1024 * 1024 * 1024);

        // Fiziksel diske bağlı bölümler arasından
        // test dosyasına yeterli alanı olan bölümü seç
        string drive = FindSuitableTestDrive(disk, targetBytes);

        if (string.IsNullOrWhiteSpace(drive))
        {
            MessageBox.Show(
                "Seçilen fiziksel diske bağlı bölümlerde " +
                "test dosyası için yeterli boş alan bulunamadı.\n\n" +
                $"Gerekli alan: {FormatSize(targetBytes)}\n\n" +
                $"Disk üzerindeki bölümler: {disk.DriveLetter}",
                "Yetersiz Alan",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        // Seçilen sürücünün hazır olup olmadığını kontrol et
        try
        {
            var driveInfo = new DriveInfo(drive);

            if (!driveInfo.IsReady)
            {
                MessageBox.Show(
                    "Seçilen sürücü hazır değil.",
                    "Hata",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "Disk Bilgisi Hatası",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            return;
        }

        // Test hazırlıkları
        SetTestRunning(true);

        DeviceEvents.Clear();

        lock (DisconnectSync)
        {
            TestedDiskDisconnected = false;
            TestedDiskDisconnectTime = null;
            TestedDiskDisconnectPath = "";
        }

        SummaryBox.Clear();
        TestProgress.Value = 0;

        StatusText.Text = "Okuma testi hazırlanıyor...";

        TestCancellation = new CancellationTokenSource();

        CancellationToken token = TestCancellation.Token;

        try
        {
            await Task.Run(() =>
                RunReadTestAsync(
                    disk,
                    drive,
                    targetBytes,
                    TimeSpan.FromMinutes(minutes),
                    token));
        }
        finally
        {
            TestCancellation?.Dispose();
            TestCancellation = null;

            SetTestRunning(false);
        }
    }


    private async Task RunReadTestAsync(
        DiskInfo disk,
        string drive,
        long targetBytes,
        TimeSpan duration,
        CancellationToken token)
    {
        string root = drive.EndsWith("\\") ? drive : drive + "\\";

        string testDirectory =
            Path.Combine(root, "StorageConnectionStabilityTest");

        string testFile = Path.Combine(
            testDirectory,
            $"SCS_ReadTest_{DateTime.Now:yyyyMMdd_HHmmss_fff}.bin");

        const int bufferSize = 4 * 1024 * 1024; // 4 MB

        byte[] buffer = new byte[bufferSize];

        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = (byte)((i * 31 + 17) & 0xFF);

        long totalRead = 0;
        var speeds = new List<double>();

        string status = "BİLİNMİYOR";
        string failureReason = "";
        DateTime? failureTime = null;
        string? errorMessage = null;
        
        bool cleanupSuccess = false;

        DateTime operationStart = DateTime.Now;
        Stopwatch readWatch = new Stopwatch();

        // Kesinti veya I/O hatası anındaki değerler
        long totalReadAtFailure = 0;
        double elapsedAtFailureSeconds = 0;
        double averageSpeedAtFailure = 0;
        bool failureSnapshotCaptured = false;

        void CaptureFailureSnapshot(DateTime? eventTime = null)
        {
            if (failureSnapshotCaptured)
                return;

            failureSnapshotCaptured = true;
            failureTime = eventTime ?? DateTime.Now;

            totalReadAtFailure = totalRead;
            elapsedAtFailureSeconds = readWatch.Elapsed.TotalSeconds;

            averageSpeedAtFailure = elapsedAtFailureSeconds > 0
                ? totalReadAtFailure / 1024d / 1024d / elapsedAtFailureSeconds
                : 0;
        }

        void MarkDisconnect(string reason)
        {
            status = "BAĞLANTI KESİNTİSİ";
            failureReason = reason;

            CaptureFailureSnapshot(
                TestedDiskDisconnectTime ?? DateTime.Now);
        }

        try
        {
            Directory.CreateDirectory(testDirectory);

            // Ölçüm başlamadan önce dosyaya gerçek veri yazılır.
            Dispatcher.Invoke(() =>
                StatusText.Text = "Okuma testi hazırlanıyor – test dosyası yazılıyor...");

            using (var output = new FileStream(
                testFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize,
                FileOptions.SequentialScan))
            {
                 long prepared = 0;

                while (prepared < targetBytes)
                {
                    token.ThrowIfCancellationRequested();

                    if (TestedDiskDisconnected)
                        throw new IOException("Test dosyası hazırlanırken cihaz bağlantısı kesildi.");

                    int count = (int)Math.Min(buffer.Length, targetBytes - prepared);

                    output.Write(buffer, 0, count);
                    prepared += count;

                    double prepProgress = prepared * 10d / targetBytes;

                    Dispatcher.Invoke(() =>
                    {
                        TestProgress.Value = Math.Min(10, prepProgress);
                        StatusText.Text =
                            $"Dosya hazırlanıyor: {FormatSize(prepared)} / " +
                            $"{FormatSize(targetBytes)}";
                    });
                }

                output.Flush(true);
            }

            token.ThrowIfCancellationRequested();

            if (TestedDiskDisconnected)
            {
                MarkDisconnect(
    "Okuma başlamadan önce cihaz bağlantısı kesildi.");
            }
            else
            {
                // Okuma süresi ve hız ölçümü burada başlar.
                readWatch.Start();

                using var input = new FileStream(
                    testFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize,
                    FileOptions.SequentialScan);

                while (readWatch.Elapsed < duration)
                {
                    token.ThrowIfCancellationRequested();

                    if (TestedDiskDisconnected)
                    {
                        MarkDisconnect(
    "Okuma testi sırasında cihaz çıkarma olayı algılandı.");
                        break;
                    }

                    input.Position = 0;
                    long bytesThisPass = 0;

                    while (bytesThisPass < targetBytes &&
                           readWatch.Elapsed < duration)
                    {
                        token.ThrowIfCancellationRequested();

                        if (TestedDiskDisconnected)
                        {
                            MarkDisconnect(
    "Okuma testi sırasında cihaz çıkarma olayı algılandı.");
                            break;
                        }

                        Stopwatch chunkWatch = Stopwatch.StartNew();

                        int read = input.Read(
                            buffer,
                            0,
                            (int)Math.Min(buffer.Length, targetBytes - bytesThisPass));

                        chunkWatch.Stop();

                        if (read == 0)
                            throw new EndOfStreamException(
                                "Test dosyası beklenenden önce sona erdi.");

                        bytesThisPass += read;
                        totalRead += read;

                        double seconds = Math.Max(
                            chunkWatch.Elapsed.TotalSeconds, 0.000001);

                        speeds.Add(read / 1024d / 1024d / seconds);

                        double progress =
                            readWatch.Elapsed.TotalSeconds /
                            duration.TotalSeconds * 100d;

                        Dispatcher.Invoke(() =>
                        {
                            TestProgress.Value = 10 + Math.Min(90, progress * 0.9);

                            StatusText.Text =
                                $"Okunuyor: {FormatSize(totalRead)} toplam veri | " +
                                $"Geçen süre: {readWatch.Elapsed:hh\\:mm\\:ss}";
                        });
                    }

                    if (status == "BAĞLANTI KESİNTİSİ")
                        break;
                }

                readWatch.Stop();

                if (status == "BİLİNMİYOR")
                    status = "BAŞARILI";
            }
        }
        catch (OperationCanceledException)
        {
            readWatch.Stop();
            status = "KULLANICI TARAFINDAN DURDURULDU";
            failureReason = "Test kullanıcı tarafından durduruldu.";
        }
        catch (Exception ex)
        {
            readWatch.Stop();

            DateTime ioErrorTime = DateTime.Now;
            bool disconnectDetected = TestedDiskDisconnected;

            if (!disconnectDetected)
            {
                disconnectDetected =
                    await WaitForDisconnectAfterIoErrorAsync(ioErrorTime);
            }

            if (disconnectDetected)
            {
                MarkDisconnect(
                    "Okuma işlemi sırasında hata oluştu ve cihaz bağlantı kesintisi algılandı.");
            }
            else
            {
                status = "BAĞLANTI / I/O HATASI";
                failureReason = "Okuma işlemi başarısız oldu.";

                CaptureFailureSnapshot(ioErrorTime);
            }

            errorMessage = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            readWatch.Stop();

            try
            {
                if (File.Exists(testFile))
                    File.Delete(testFile);

                cleanupSuccess = !File.Exists(testFile);

                if (Directory.Exists(testDirectory) &&
                    Directory.GetFiles(testDirectory).Length == 0)
                {
                    Directory.Delete(testDirectory);
                }
            }
            catch
            {
                cleanupSuccess = false;
            }
        }

        DateTime endTime = DateTime.Now;
        double elapsedSeconds = readWatch.Elapsed.TotalSeconds;
        double averageSpeed = elapsedSeconds > 0
            ? totalRead / 1024d / 1024d / elapsedSeconds
            : 0;

        var report = new StringBuilder();

        report.AppendLine("STORAGE CONNECTION STABILITY TEST RAPORU");
        report.AppendLine("Sürekli okuma testi - v0.4.0-alpha");
        report.AppendLine();

        report.AppendLine($"Rapor tarihi       : {DateTime.Now:dd.MM.yyyy HH:mm:ss}");
        report.AppendLine($"Test başlangıcı    : {operationStart:dd.MM.yyyy HH:mm:ss}");
        report.AppendLine($"Test bitişi        : {endTime:dd.MM.yyyy HH:mm:ss}");
        report.AppendLine($"Sürücü             : {drive}");
        report.AppendLine($"Disk               : PhysicalDrive{disk.DiskNumber}");
        report.AppendLine($"Model              : {disk.Model}");
        report.AppendLine($"Kapasite           : {disk.SizeText}");
        report.AppendLine($"USB VID/PID        : {disk.UsbParentVidPid}");
        report.AppendLine($"USB cihazı         : {disk.UsbParentName}");
        report.AppendLine($"USB PNP            : {disk.UsbParentDeviceId}");
        report.AppendLine();

        report.AppendLine("TEST PARAMETRELERİ");
        report.AppendLine($"Test dosyası boyutu: {FormatSize(targetBytes)}");
        report.AppendLine($"Hedef süre         : {duration}");
        report.AppendLine($"Okuma süresi       : {readWatch.Elapsed}");
        report.AppendLine($"Toplam okunan veri : {FormatSize(totalRead)}");
        report.AppendLine("Okuma yöntemi      : Ardışık dosya okuma, Windows dosya önbelleği etkin olabilir.");
        report.AppendLine();

        report.AppendLine("HIZ SONUÇLARI");
        report.AppendLine($"Minimum blok hızı  : {Min(speeds):0.00} MB/s");
        report.AppendLine($"Maksimum blok hızı : {Max(speeds):0.00} MB/s");
        report.AppendLine($"Ortalama okuma hızı: {averageSpeed:0.00} MB/s");
        report.AppendLine();

        if (failureSnapshotCaptured)
        {
            report.AppendLine();
            report.AppendLine("KESİNTİ / HATA ANINDAKİ DURUM");

            report.AppendLine(
                $"Geçen süre         : {TimeSpan.FromSeconds(elapsedAtFailureSeconds).ToString(@"hh\:mm\:ss\.fff")}");

            report.AppendLine(
                $"Okunan veri        : {FormatSize(totalReadAtFailure)}");

            report.AppendLine(
                $"Ortalama hız       : {averageSpeedAtFailure:0.00} MB/s");

            if (status == "BAĞLANTI KESİNTİSİ")
            {
                report.AppendLine(
                    "Durdurma nedeni    : Windows disk arabirimini kaldırdı.");
            }
        }

        if (TestedDiskDisconnectTime.HasValue)
            report.AppendLine($"Kesinti zamanı     : {TestedDiskDisconnectTime:dd.MM.yyyy HH:mm:ss.fff}");

        if (!string.IsNullOrWhiteSpace(TestedDiskDisconnectPath))
            report.AppendLine($"Cihaz yolu         : {TestedDiskDisconnectPath}");

        if (failureTime.HasValue)
            report.AppendLine($"Hata zamanı        : {failureTime:dd.MM.yyyy HH:mm:ss.fff}");

        if (!string.IsNullOrWhiteSpace(failureReason))
            report.AppendLine($"Açıklama           : {failureReason}");

        if (!string.IsNullOrWhiteSpace(errorMessage))
            report.AppendLine($"Hata ayrıntısı     : {errorMessage}");

        report.AppendLine($"Test dosyası       : {testFile}");
        report.AppendLine($"Dosya temizliği    : {(cleanupSuccess ? "Başarılı" : "Başarısız / dosya kalmış olabilir")}");

        report.AppendLine();
        report.AppendLine("Not: Bu test bağlantı ve dosya okuma işlemini değerlendirir; disk sağlık testi değildir. Windows önbelleği okuma hızını etkileyebilir.");

        SaveReport(report.ToString());

        string summary =
    $"Test: {duration.TotalMinutes:0} dk sürekli okuma, " +
    $"{FormatSize(targetBytes)} test dosyası. " +
    $"Okunan veri: {FormatSize(totalRead)}; " +
    $"ortalama ölçülen hız: {averageSpeed:0.00} MB/s. " +
    $"Sonuç: {status}.";

        if (status == "BAĞLANTI KESİNTİSİ" && failureSnapshotCaptured)
        {
            summary +=
                $" Kesinti anı: " +
                $"{TimeSpan.FromSeconds(elapsedAtFailureSeconds).ToString(@"hh\:mm\:ss")}; " +
                $"kesintiye kadar okunan veri: {FormatSize(totalReadAtFailure)}; " +
                $"ortalama hız: {averageSpeedAtFailure:0.00} MB/s.";
        }

        Dispatcher.Invoke(() =>
        {
            SummaryBox.Text = summary;

            if (status == "BAŞARILI")
            {
                TestProgress.Value = 100;
                StatusText.Text = "Okuma testi tamamlandı";
            }
            else
            {
                StatusText.Text = $"Okuma testi tamamlandı – {status}";
            }

            DetailBox.Text = BuildDeviceDetail(disk);
        });
    }

    private async Task<bool> WaitForDisconnectAfterIoErrorAsync(
    DateTime ioErrorTime,
    int waitMilliseconds = 2000)
    {
        const int checkInterval = 50;

        int elapsed = 0;

        while (elapsed < waitMilliseconds)
        {
            lock (DisconnectSync)
            {
                if (TestedDiskDisconnected &&
                    TestedDiskDisconnectTime.HasValue &&
                    TestedDiskDisconnectTime.Value >= ioErrorTime)
                {
                    return true;
                }
            }

            await Task.Delay(checkInterval);

            elapsed += checkInterval;
        }

        return false;
    }
    // ---------------------------------------------------------
    // TEST MOTORU
    // ---------------------------------------------------------

    private async Task RunWriteTestAsync(
        DiskInfo disk,
        string drive,
        long targetBytes,
        CancellationToken token)
    {
        string root =
            drive.EndsWith("\\")
                ? drive
                : drive + "\\";

        string testDirectory =
            Path.Combine(root, "StorageConnectionStabilityTest");

        Directory.CreateDirectory(testDirectory);

        string fileName =
            $"SCS_Test_{DateTime.Now:yyyyMMdd_HHmmss_fff}.bin";

        string testFile =
            Path.Combine(testDirectory, fileName);

        const int bufferSize =
            64 * 1024 * 1024; // 64 MB

        byte[] buffer =
            new byte[bufferSize];

        // Sıfır yerine tekrarlanabilir veri paterni
        // kullanıyoruz.
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] =
                (byte)((i * 31 + 17) & 0xFF);
        }

        long totalWritten = 0;

        var speeds = new List<double>();

        Stopwatch totalWatch =
            Stopwatch.StartNew();

        string resultStatus =
            "BİLİNMİYOR";

        string failureReason = "";

        DateTime? failureTime = null;

        int? win32Error = null;

        string? win32Message = null;

        DateTime startTime =
            DateTime.Now;

        Dispatcher.Invoke(() =>
        {
            StatusText.Text =
                "Test ediliyor – Veri yazılıyor...";

            TestProgress.Value = 0;
        });

        IntPtr handle =
            NativeMethods.CreateFile(
                testFile,
                NativeMethods.GENERIC_WRITE,
                NativeMethods.FILE_SHARE_READ |
                NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.CREATE_ALWAYS,
                NativeMethods.FILE_ATTRIBUTE_NORMAL |
                NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN,
                IntPtr.Zero);

        if (handle == NativeMethods.INVALID_HANDLE_VALUE)
        {
            int error =
                Marshal.GetLastWin32Error();

            resultStatus =
                "DOSYA AÇILAMADI";

            failureTime =
                DateTime.Now;

            win32Error = error;

            win32Message =
                new System.ComponentModel.Win32Exception(error)
                    .Message;

            failureReason =
                "Test dosyası oluşturulamadı.";

            string finalReport =
                BuildReport(
                    disk,
                    drive,
                    targetBytes,
                    startTime,
                    DateTime.Now,
                    totalWritten,
                    speeds,
                    resultStatus,
                    failureReason,
                    failureTime,
                    win32Error,
                    win32Message,
                    testFile);

            SaveReport(finalReport);

            SummaryBox.Text =
                $"SONUÇ: Test dosyası oluşturulamadı. " +
                $"Windows hata kodu: {error}.";

            return;
        }

        try
        {
            while (totalWritten < targetBytes)
            {
                token.ThrowIfCancellationRequested();

                if (TestedDiskDisconnected)
                {
                    resultStatus =
                        "BAĞLANTI KESİNTİSİ";

                    failureTime =
                        TestedDiskDisconnectTime ?? DateTime.Now;

                    failureReason =
                        "Test sırasında seçilen depolama cihazının " +
                        "Windows cihaz çıkarma olayı algılandı.";

                    break;
                }

                int toWrite =
                    (int)Math.Min(
                        bufferSize,
                        targetBytes - totalWritten);

                Stopwatch chunkWatch =
                    Stopwatch.StartNew();

                bool success =
                    NativeMethods.WriteFile(
                        handle,
                        buffer,
                        toWrite,
                        out uint written,
                        IntPtr.Zero);

                chunkWatch.Stop();

                if (!success ||
    written != toWrite)
                {
                    int error =
                        Marshal.GetLastWin32Error();

                    DateTime ioErrorTime =
                        DateTime.Now;

                    bool disconnectDetected =
                        TestedDiskDisconnected;

                    if (!disconnectDetected)
                    {
                        disconnectDetected =
                            await WaitForDisconnectAfterIoErrorAsync(
                                ioErrorTime);
                    }

                    failureTime =
                        disconnectDetected &&
                        TestedDiskDisconnectTime.HasValue
                            ? TestedDiskDisconnectTime.Value
                            : ioErrorTime;

                    win32Error = error;

                    win32Message =
                        new System.ComponentModel.Win32Exception(error)
                            .Message;

                    totalWritten += written;

                    if (disconnectDetected)
                    {
                        failureReason =
                            "Test sırasında seçilen depolama cihazının " +
                            "bağlantı kesintisi algılandı. Windows I/O " +
                            "hatası ile cihaz çıkarma olayı aynı test oturumu " +
                            "içerisinde ilişkilendirildi.";

                        resultStatus =
                            "BAĞLANTI KESİNTİSİ";
                    }
                    else
                    {
                        failureReason =
                            "Dosya yazma işlemi sırasında Windows I/O hatası " +
                            "oluştu; test edilen cihazın çıkarıldığına dair " +
                            "cihaz olayı algılanmadı.";

                        resultStatus =
                            "BAĞLANTI / I/O HATASI";
                    }

                    break;
                }

                totalWritten += written;

                if (TestedDiskDisconnected)
                {
                    resultStatus =
                        "BAĞLANTI KESİNTİSİ";

                    failureTime =
                        TestedDiskDisconnectTime ?? DateTime.Now;

                    failureReason =
                        "Test sırasında seçilen depolama cihazının " +
                        "Windows cihaz çıkarma olayı algılandı.";

                    break;
                }

                double seconds =
                    Math.Max(
                        chunkWatch.Elapsed.TotalSeconds,
                        0.000001);

                double speedMB =
                    written / 1024d / 1024d / seconds;

                speeds.Add(speedMB);

                // Her bloktan sonra diske flush.
                bool flushOk =
                    NativeMethods.FlushFileBuffers(handle);

                if (!flushOk)
                {
                    int error =
                        Marshal.GetLastWin32Error();

                    DateTime ioErrorTime =
                        DateTime.Now;

                    bool disconnectDetected =
                        TestedDiskDisconnected;

                    if (!disconnectDetected)
                    {
                        disconnectDetected =
                            await WaitForDisconnectAfterIoErrorAsync(
                                ioErrorTime);
                    }

                    failureTime =
                        disconnectDetected &&
                        TestedDiskDisconnectTime.HasValue
                            ? TestedDiskDisconnectTime.Value
                            : ioErrorTime;

                    win32Error = error;

                    win32Message =
                        new System.ComponentModel.Win32Exception(error)
                            .Message;

                    if (disconnectDetected)
                    {
                        failureReason =
                            "Test sırasında depolama cihazı bağlantısı kesildi; " +
                            "FlushFileBuffers işlemi başarısız oldu.";

                        resultStatus =
                            "BAĞLANTI KESİNTİSİ";
                    }
                    else
                    {
                        failureReason =
                            "FlushFileBuffers sırasında Windows I/O hatası oluştu; " +
                            "cihaz çıkarma olayı algılanmadı.";

                        resultStatus =
                            "BAĞLANTI / I/O HATASI";
                    }

                    break;
                }

                double progress =
                    targetBytes == 0
                        ? 0
                        : totalWritten * 100d /
                          targetBytes;

                Dispatcher.Invoke(() =>
                {
                    TestProgress.Value =
                        Math.Min(100, progress);

                    StatusText.Text =
    $"Test ediliyor – Veri yazılıyor: " +
    $"{FormatSize(totalWritten)} / " +
    $"{FormatSize(targetBytes)}   " +
    $"{progress:0.0}%   " +
    $"Anlık: {speedMB:0.0} MB/s";
                });
            }

            if (resultStatus == "BİLİNMİYOR")
            {
                resultStatus =
                    totalWritten >= targetBytes
                        ? "BAŞARILI"
                        : "TAMAMLANMADI";
            }
        }
        catch (OperationCanceledException)
        {
            resultStatus =
                "KULLANICI TARAFINDAN DURDURULDU";

            failureReason =
                "Test kullanıcı tarafından durduruldu.";
        }
        catch (Exception ex)
        {
            resultStatus =
                "BEKLENMEYEN HATA";

            failureReason =
                ex.Message;

            failureTime =
                DateTime.Now;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);

            totalWatch.Stop();
        }

        DateTime endTime =
            DateTime.Now;

        // Test dosyasını temizlemeye çalış.
        bool deleteSuccess = false;

        try
        {
            if (File.Exists(testFile))
            {
                File.Delete(testFile);
            }

            deleteSuccess = true;

            if (Directory.Exists(testDirectory) &&
                Directory.GetFiles(testDirectory).Length == 0)
            {
                Directory.Delete(testDirectory);
            }
        }
        catch
        {
            // Rapor içerisinde belirtilir.
        }

        string report =
            BuildReport(
                disk,
                drive,
                targetBytes,
                startTime,
                endTime,
                totalWritten,
                speeds,
                resultStatus,
                failureReason,
                failureTime,
                win32Error,
                win32Message,
                testFile);

        report +=
            $"\r\nTest dosyası temizliği: " +
            (deleteSuccess
                ? "Başarılı"
                : "Başarısız / dosya kalmış olabilir.");

        SaveReport(report);

        string summary =
            BuildShortSummary(
                drive,
                targetBytes,
                totalWritten,
                resultStatus,
                failureTime,
                win32Error,
                win32Message);

        Dispatcher.Invoke(() =>
        {
            TestProgress.Value =
                resultStatus == "BAŞARILI"
                    ? 100
                    : TestProgress.Value;

            if (resultStatus == "BAŞARILI")
            {
                StatusText.Text =
                    "Yazma testi tamamlandı";
            }
            else if (resultStatus == "KULLANICI TARAFINDAN DURDURULDU")
            {
                StatusText.Text =
                    "Test kullanıcı tarafından durduruldu";
            }
            else if (resultStatus == "BAĞLANTI / I/O HATASI")
            {
                StatusText.Text =
                    "Test durduruldu – Bağlantı / I/O hatası";
            }
            else
            {
                StatusText.Text =
                    $"Test tamamlandı – {resultStatus}";
            }

            SummaryBox.Text =
                summary;

            DetailBox.Text =
                BuildDeviceDetail(disk);
        });
    }


    // ---------------------------------------------------------
    // RAPOR
    // ---------------------------------------------------------

    private string BuildReport(
        DiskInfo disk,
        string drive,
        long targetBytes,
        DateTime start,
        DateTime end,
        long totalWritten,
        List<double> speeds,
        string status,
        string failureReason,
        DateTime? failureTime,
        int? errorCode,
        string? errorMessage,
        string testFile)
    {
        double average =
            speeds.Count > 0
                ? Average(speeds)
                : 0;

        double minimum =
            speeds.Count > 0
                ? Min(speeds)
                : 0;

        double maximum =
            speeds.Count > 0
                ? Max(speeds)
                : 0;

        var sb =
            new StringBuilder();

        sb.AppendLine(
            "STORAGE CONNECTION STABILITY TEST RAPORU");

        sb.AppendLine(
            "========================================");

        sb.AppendLine();

        sb.AppendLine(
            $"Rapor tarihi       : {DateTime.Now:dd.MM.yyyy HH:mm:ss.fff}");

        sb.AppendLine(
            $"Test başlangıcı    : {start:dd.MM.yyyy HH:mm:ss.fff}");

        sb.AppendLine(
            $"Test bitişi        : {end:dd.MM.yyyy HH:mm:ss.fff}");

        sb.AppendLine(
            $"Test süresi        : {(end - start)}");

        sb.AppendLine();

        sb.AppendLine("İŞLETİM SİSTEMİ");
        sb.AppendLine("----------------");

        sb.AppendLine(
            $"OS                 : {Environment.OSVersion}");

        sb.AppendLine(
            $"64-bit              : {Environment.Is64BitOperatingSystem}");

        sb.AppendLine(
            $"Bilgisayar          : {Environment.MachineName}");

        sb.AppendLine();

        sb.AppendLine("TEST EDİLEN BİRİM");
        sb.AppendLine("-----------------");

        sb.AppendLine(
            $"Sürücü              : {drive}");

        sb.AppendLine(
            $"Disk                : PhysicalDrive{disk.DiskNumber}");

        sb.AppendLine(
            $"Model               : {disk.Model}");

        sb.AppendLine(
            $"Kapasite            : {disk.SizeText}");

        sb.AppendLine(
            $"Arayüz              : {disk.InterfaceType}");

        sb.AppendLine(
            $"Seri No             : {disk.SerialNumber}");

        sb.AppendLine();


        sb.AppendLine("KONTROLCÜ / USB BAĞLANTISI");
        sb.AppendLine("---------------------------");

        sb.AppendLine(
            $"VID / PID           : {disk.VidPid}");

        sb.AppendLine(
            $"Windows cihaz adı   : {disk.DeviceName}");

        sb.AppendLine(
            $"Üretici             : {disk.Manufacturer}");

        sb.AppendLine(
            $"Windows Service     : {disk.Service}");

        sb.AppendLine(
            $"PNP Device ID       : {disk.PNPDeviceID}");

        sb.AppendLine();

        sb.AppendLine("USB PARENT BİLGİLERİ");
        sb.AppendLine("--------------------");

        sb.AppendLine(
            $"Cihaz adı           : {disk.UsbParentName}");

        sb.AppendLine(
            $"Üretici             : {disk.UsbParentManufacturer}");

        sb.AppendLine(
            $"VID / PID           : {disk.UsbParentVidPid}");

        sb.AppendLine(
            $"Hardware ID         : {disk.UsbParentHardwareId}");

        sb.AppendLine(
            $"Sınıf               : {disk.UsbParentClass}");

        sb.AppendLine(
            $"Windows Service     : {disk.UsbParentService}");

        sb.AppendLine(
            $"PNP Device ID       : {disk.UsbParentDeviceId}");

        sb.AppendLine(
            $"PNP cihaz zinciri   : {disk.UsbParentChain}");

        sb.AppendLine();

        sb.AppendLine(
            "Not: Kontrolcü/bridge çipi Windows tarafından açıkça " +
            "tanımlanmıyorsa çip modeli hakkında tahmin yapılmamıştır.");

        sb.AppendLine();


        sb.AppendLine("TEST YÖNTEMİ");
        sb.AppendLine("------------");

        sb.AppendLine(
            "Seçilen sürücü üzerinde gerçek bir dosya oluşturularak " +
            "ardışık yazma işlemi gerçekleştirilmiştir.");

        sb.AppendLine(
            "Her yazma bloğundan sonra FlushFileBuffers uygulanarak " +
            "Windows I/O sonucunun kontrol edilmesi sağlanmıştır.");

        sb.AppendLine(
            "Yazma işlemi sırasında Windows tarafından bildirilen " +
            "I/O hataları anında kaydedilmiştir.");

        sb.AppendLine(
            "Test, depolama medyasının sağlık durumunu belirlemek " +
            "amacıyla yapılmamıştır.");

        sb.AppendLine();

        sb.AppendLine("TEST PARAMETRELERİ");
        sb.AppendLine("------------------");

        sb.AppendLine(
            $"Hedef veri miktarı : {FormatSize(targetBytes)}");

        sb.AppendLine(
            $"Blok boyutu        : 64 MB");

        sb.AppendLine(
            $"Yazılan veri       : {FormatSize(totalWritten)}");

        sb.AppendLine();

        sb.AppendLine("HIZ SONUÇLARI");
        sb.AppendLine("-------------");

        sb.AppendLine(
            $"Minimum hız        : {minimum:0.00} MB/s");

        sb.AppendLine(
            $"Maksimum hız       : {maximum:0.00} MB/s");

        sb.AppendLine(
            $"Ortalama hız       : {average:0.00} MB/s");

        sb.AppendLine();

        sb.AppendLine("SONUÇ");
        sb.AppendLine("-----");

        sb.AppendLine(
            $"Durum              : {status}");

        if (TestedDiskDisconnected)
        {
            sb.AppendLine(
                "Bağlantı kesintisi : EVET");

            sb.AppendLine(
                $"Kesinti zamanı     : " +
                $"{TestedDiskDisconnectTime:dd.MM.yyyy HH:mm:ss.fff}");

            sb.AppendLine(
                $"Cihaz yolu         : {TestedDiskDisconnectPath}");
        }
        else
        {
            sb.AppendLine(
                "Bağlantı kesintisi : HAYIR");
        }
        
        if (failureTime.HasValue)
        {
            sb.AppendLine(
                $"Olay zamanı        : {failureTime.Value:dd.MM.yyyy HH:mm:ss.fff}");
        }

        if (errorCode.HasValue)
        {
            sb.AppendLine(
                $"Windows hata kodu  : {errorCode.Value}");

            sb.AppendLine(
                $"Windows hata mesajı: {errorMessage}");
        }

        if (!string.IsNullOrWhiteSpace(failureReason))
        {
            sb.AppendLine(
                $"Açıklama           : {failureReason}");
        }

        sb.AppendLine();

        sb.AppendLine("TEST DOSYASI");
        sb.AppendLine("------------");

        sb.AppendLine(
            $"Dosya              : {testFile}");

        sb.AppendLine();

        sb.AppendLine("SERVİS FORMU İÇİN KISA SONUÇ");
        sb.AppendLine("-----------------------------");

        sb.AppendLine(
            BuildShortSummary(
                drive,
                targetBytes,
                totalWritten,
                status,
                failureTime,
                errorCode,
                errorMessage));

        return sb.ToString();
    }


    // ---------------------------------------------------------
    // KISA SERVİS FORMU SONUCU
    // ---------------------------------------------------------

    private string BuildShortSummary(
        string drive,
        long targetBytes,
        long written,
        string status,
        DateTime? failureTime,
        int? errorCode,
        string? errorMessage)
    {
        if (status == "BAŞARILI")
        {
            return
                $"Test: {FormatSize(targetBytes)} ardışık yazma testi. " +
                $"Sonuç: {FormatSize(written)} veri kesintisiz yazıldı, " +
                $"bağlantı/I/O kesintisi tespit edilmedi.";
        }

        if (status == "BAĞLANTI KESİNTİSİ")
        {
            string time =
                failureTime.HasValue
                    ? failureTime.Value.ToString(
                        "dd.MM.yyyy HH:mm:ss.fff")
                    : "-";

            string ioResult =
                errorCode.HasValue
                    ? $"{errorCode.Value} ({errorMessage})"
                    : "I/O hatası alınmadı";

            return
                $"Test: {FormatSize(targetBytes)} ardışık yazma testi. " +
                $"Sonuç: {FormatSize(written)} veri yazıldıktan sonra " +
                $"test edilen depolama bağlantısının kesildiği tespit edildi. " +
                $"Olay zamanı: {time}. " +
                $"Windows I/O sonucu: {ioResult}.";
        }

        if (status == "BAĞLANTI / I/O HATASI")
        {
            string time =
                failureTime.HasValue
                    ? failureTime.Value.ToString(
                        "dd.MM.yyyy HH:mm:ss.fff")
                    : "-";

            return
                $"Test: {FormatSize(targetBytes)} ardışık yazma testi. " +
                $"Sonuç: {FormatSize(written)} veri sonrasında " +
                $"Windows I/O hatası tespit edildi; cihaz çıkarma olayı " +
                $"algılanmadı. Olay: {time}, Windows hata kodu: " +
                $"{errorCode} ({errorMessage}).";
        }

        if (status == "KULLANICI TARAFINDAN DURDURULDU")
        {
            return
                $"Test: {FormatSize(targetBytes)} ardışık yazma testi. " +
                $"Sonuç: Test kullanıcı tarafından {FormatSize(written)} " +
                $"veri yazıldıktan sonra durduruldu.";
        }

        return
            $"Test: {FormatSize(targetBytes)} ardışık yazma testi. " +
            $"Sonuç: {status}. Yazılan veri: {FormatSize(written)}.";
    }


    // ---------------------------------------------------------
    // RAPORU KAYDET
    // ---------------------------------------------------------

    private void SaveReport(string report)
    {
        try
        {
            string reportDirectory =
                Path.Combine(
                    AppContext.BaseDirectory,
                    "Reports");

            Directory.CreateDirectory(reportDirectory);

            string file =
                Path.Combine(
                    reportDirectory,
                    $"SCS_Report_{DateTime.Now:yyyyMMdd_HHmmss_fff}.txt");

            File.WriteAllText(
                file,
                $"Seçilen disk profili: {profile}{Environment.NewLine}{report}",
                Encoding.UTF8);

            Dispatcher.Invoke(() =>
            {
                StatusText.Text =
                    $"Rapor oluşturuldu: {Path.GetFileName(file)}";
            });
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                StatusText.Text =
                    "Rapor kaydedilemedi: " + ex.Message;
            });
        }
    }


    // ---------------------------------------------------------
    // DETAY GÖRÜNTÜ
    // ---------------------------------------------------------

    private string BuildDeviceDetail(DiskInfo d)
    {
        return
$@"MODEL
{d.Model}

Kapasite
{d.SizeText}

Windows Disk
PhysicalDrive{d.DiskNumber}

Sürücü
{d.DriveLetter}

Arayüz
{d.InterfaceType}

USB / PNP
{d.PNPDeviceID}

VID / PID
{d.VidPid}

Windows Cihaz Adı
{d.DeviceName}

Üretici
{d.Manufacturer}

Windows Service
{d.Service}

Seri No
{d.SerialNumber}

USB PARENT CİHAZ
{d.UsbParentName}

USB PARENT ÜRETİCİ
{d.UsbParentManufacturer}

USB PARENT VID / PID
{d.UsbParentVidPid}

USB PARENT HARDWARE ID
{d.UsbParentHardwareId}

USB PARENT SINIFI
{d.UsbParentClass}

USB PARENT WINDOWS SERVICE
{d.UsbParentService}

USB PARENT PNP DEVICE ID
{d.UsbParentDeviceId}

PNP CİHAZ ZİNCİRİ
{d.UsbParentChain}

Kontrolcü / bridge:
Windows tarafından doğrudan çip modeli bildiriliyorsa
cihaz adı / PNP bilgisi rapora alınır.
Model açıkça bildirilmiyorsa tahmin yapılmaz.";
    }


    // ---------------------------------------------------------
    // STOP
    // ---------------------------------------------------------

    private void StopButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        TestCancellation?.Cancel();
    }


    // ---------------------------------------------------------
    // YENİLE
    // ---------------------------------------------------------

    private void Refresh_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (TestCancellation != null)
            return;

        LoadSystem();
        LoadDisks();

        DetailBox.Clear();
        SummaryBox.Clear();

        StatusText.Text =
            "Bilgiler yenilendi.";
    }


    // ---------------------------------------------------------
    // BUTON DURUMLARI
    // ---------------------------------------------------------

    private void SetTestRunning(bool running)
    {
        profile = $"{((ComboBoxItem)MediaBox.SelectedItem).Content} / {((ComboBoxItem)FormBox.SelectedItem).Content}";
        StartButton.IsEnabled = !running;
        ReadStartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        DiskGrid.IsEnabled = !running;

        ReadSizeBox.IsEnabled = !running;
        ReadDurationBox.IsEnabled = !running;
        SizeBox.IsEnabled = !running;
        UpdateControls();
    }


    // ---------------------------------------------------------
    // YARDIMCI
    // ---------------------------------------------------------

    private static string FormatSize(long bytes)
    {
        double gb =
            bytes / 1024d / 1024d / 1024d;

        if (gb >= 1)
            return $"{gb:0.00} GB";

        double mb =
            bytes / 1024d / 1024d;

        return $"{mb:0.00} MB";
    }


    private static double Average(List<double> values)
    {
        double sum = 0;

        foreach (double value in values)
            sum += value;

        return values.Count == 0
            ? 0
            : sum / values.Count;
    }


    private static double Min(List<double> values)
    {
        double result = double.MaxValue;

        foreach (double value in values)
        {
            if (value < result)
                result = value;
        }

        return result == double.MaxValue
            ? 0
            : result;
    }


    private static double Max(List<double> values)
    {
        double result = 0;

        foreach (double value in values)
        {
            if (value > result)
                result = value;
        }

        return result;
    }
}


// =============================================================
// DİSK BİLGİ SINIFI
// =============================================================

public class DiskInfo
{
    public int DiskNumber { get; set; }

    public string DeviceId { get; set; } = "";

    public string Model { get; set; } = "";

    public string InterfaceType { get; set; } = "";

    public string PNPDeviceID { get; set; } = "";

    public string SerialNumber { get; set; } = "";

    public long SizeBytes { get; set; }

    public string SizeText { get; set; } = "";

    public string DriveLetter { get; set; } = "";

    public string VidPid { get; set; } = "";

    public string DeviceName { get; set; } = "";

    public string Manufacturer { get; set; } = "";

    public string Service { get; set; } = "";

    public string DeviceInterfacePath { get; set; } = "";

    public string VolumeGuid { get; set; } = "";

    // ---------------------------------------------------------
    // USB PARENT / CONTROLLER BİLGİLERİ - v0.3.0
    // ---------------------------------------------------------

    public string UsbParentDeviceId { get; set; } = "";

    public string UsbParentName { get; set; } = "";

    public string UsbParentManufacturer { get; set; } = "";

    public string UsbParentHardwareId { get; set; } = "";

    public string UsbParentClass { get; set; } = "";

    public string UsbParentService { get; set; } = "";

    public string UsbParentVidPid { get; set; } = "";

    public string UsbParentChain { get; set; } = "";
}


// =============================================================
// WINDOWS NATIVE API
// =============================================================

internal static class NativeMethods
{
    public const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
    public static readonly IntPtr INVALID_HANDLE_VALUE =
        new IntPtr(-1);

    public const uint GENERIC_WRITE =
        0x40000000;

    public const uint FILE_SHARE_READ =
        0x00000001;

    public const uint FILE_SHARE_WRITE =
        0x00000002;

    public const uint CREATE_ALWAYS =
        2;

    public const uint FILE_ATTRIBUTE_NORMAL =
        0x00000080;

    public const uint FILE_FLAG_SEQUENTIAL_SCAN =
        0x08000000;

    public const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    public const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;

    public static readonly Guid GUID_DEVINTERFACE_DISK =
        new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    [StructLayout(LayoutKind.Sequential)]
    public struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;

        public Guid dbcc_classguid;
        public ushort dbcc_name;

        // dbcc_name değişken uzunlukta olduğu için
        // burada sabit alan kullanmıyoruz.
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ATA_PASS_THROUGH_EX
    {
        public ushort Length;
        public ushort AtaFlags;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte ReservedAsUchar;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public uint ReservedAsUlong;
        public IntPtr DataBufferOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] PreviousTaskFile;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] CurrentTaskFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        int nInBufferSize,
        IntPtr lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    public static extern IntPtr RegisterDeviceNotification(
        IntPtr hRecipient,
        IntPtr NotificationFilter,
        int Flags);

    [DllImport(
        "user32.dll",
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterDeviceNotification(
        IntPtr Handle);

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    public static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);


    [DllImport(
        "kernel32.dll",
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteFile(
        IntPtr hFile,
        byte[] lpBuffer,
        int nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);


    [DllImport(
        "kernel32.dll",
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FlushFileBuffers(
        IntPtr hFile);


    [DllImport(
        "kernel32.dll",
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(
        IntPtr hObject);
}

