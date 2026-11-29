using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal enum MediaHubHardwareStatus
{
    Supported,
    MediaFoundationMissing,
    VendorGpuMissingEncoder,
    VirtualOrBasicAdapter,
    NoGpuDetected
}

internal sealed record MediaHubGpuAdapter(
    string Name,
    uint VendorId,
    ulong DedicatedVideoMemoryBytes,
    bool IsSoftware);

internal sealed record MediaHubHardwareReport(
    MediaHubHardwareStatus Status,
    bool HardwareTranscodeSupported,
    string Summary,
    string Detail,
    string Resolution,
    string? PrimaryGpuName,
    string? HardwareEncoderName,
    ulong DedicatedVideoMemoryBytes);

internal static unsafe class MediaHubHardwareProbe
{
    private const uint VendorNvidia = 0x10DE;
    private const uint VendorIntel = 0x8086;
    private const uint VendorAmd = 0x1002;
    private const uint VendorMicrosoft = 0x1414;
    private const uint DxgiAdapterFlagSoftware = 0x2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    private static readonly Guid DxgiFactory1Id = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid TransformId = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid FriendlyNameKey = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    private static readonly Guid VideoMajorType = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid H264Subtype = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid VideoEncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");

    internal static MediaHubHardwareReport Probe()
    {
        var adapters = EnumerateDxgiAdapters();
        bool mfAvailable = TryEnumerateHardwareH264Encoders(out var encoders);
        return Evaluate(mfAvailable, adapters, encoders);
    }

    internal static MediaHubHardwareReport Evaluate(
        bool mediaFoundationAvailable,
        IReadOnlyList<MediaHubGpuAdapter> adapters,
        IReadOnlyList<string> hardwareH264Encoders)
    {
        var primaryHardwareGpu = SelectPrimaryHardwareGpu(adapters);
        var virtualOrBasic = adapters.FirstOrDefault(a => IsVirtualOrBasicAdapter(a));

        if (!mediaFoundationAvailable)
        {
            return new MediaHubHardwareReport(
                MediaHubHardwareStatus.MediaFoundationMissing,
                HardwareTranscodeSupported: false,
                Summary: "Not currently supported — Windows Media Foundation is missing.",
                Detail: primaryHardwareGpu is not null
                    ? $"GPU detected ({FormatAdapter(primaryHardwareGpu)}), but Windows Media Foundation (mfplat.dll) is not installed on this edition of Windows."
                    : "Windows Media Foundation (mfplat.dll) is not installed on this computer.",
                Resolution:
                    "How to resolve:\n" +
                    "1. On Windows 10/11 N or KN editions: open Settings → System → Optional features → Add an optional feature → install \"Media Feature Pack\".\n" +
                    "2. On Windows Server: install the \"Desktop Experience\" / \"Media Foundation\" feature.\n" +
                    "3. Restart Windows, then click Re-check hardware (or enable GPU Media Hub later in Nest → Configuration).\n" +
                    "Note: You can still finish Nest setup now — standard zero-knowledge end-to-end streaming works without a GPU.",
                PrimaryGpuName: primaryHardwareGpu?.Name,
                HardwareEncoderName: null,
                DedicatedVideoMemoryBytes: primaryHardwareGpu?.DedicatedVideoMemoryBytes ?? 0);
        }

        string? encoderName = hardwareH264Encoders.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        if (encoderName is not null)
        {
            string gpuLabel = primaryHardwareGpu is not null
                ? $"{FormatAdapter(primaryHardwareGpu)} · {encoderName}"
                : encoderName;
            return new MediaHubHardwareReport(
                MediaHubHardwareStatus.Supported,
                HardwareTranscodeSupported: true,
                Summary: $"Supported — {gpuLabel}",
                Detail: "This computer has hardware H.264 GPU encoding ready for Nest GPU Media Hub passthrough and on-demand multi-viewer transcoding.",
                Resolution: "No action needed. Viewers remain on end-to-end encryption by default and can individually opt in to Nest GPU Media Hub in their settings.",
                PrimaryGpuName: primaryHardwareGpu?.Name ?? encoderName,
                HardwareEncoderName: encoderName,
                DedicatedVideoMemoryBytes: primaryHardwareGpu?.DedicatedVideoMemoryBytes ?? 0);
        }

        if (primaryHardwareGpu is not null)
        {
            string vendorGuidance = primaryHardwareGpu.VendorId switch
            {
                VendorNvidia =>
                    "1. Install the latest official NVIDIA Studio or Game Ready driver (avoid the Microsoft Basic Display Driver) and reboot.\n" +
                    "2. Confirm your GPU includes NVENC hardware encoding (GTX 900/1000/1600 or RTX 2000/3000/4000/5000 series; display-only cards such as GT 1030 or some MX GPUs do not include NVENC).\n" +
                    "3. Confirm the GPU is enabled in Device Manager (not disabled or error-flagged), then click Re-check hardware.",
                VendorIntel =>
                    "1. Install the latest official Intel Graphics Driver with Intel Quick Sync Video support and reboot.\n" +
                    "2. Ensure Intel integrated/Arc graphics are enabled in BIOS/UEFI and Device Manager (F-series Intel CPUs lack integrated graphics).\n" +
                    "3. Click Re-check hardware (or enable GPU Media Hub later in Nest → Configuration).",
                VendorAmd =>
                    "1. Install the latest official AMD Software: Adrenalin Edition driver (AMF/VCE hardware encoding) and reboot.\n" +
                    "2. Confirm your Radeon GPU supports AMF H.264 encoding and is enabled in Device Manager.\n" +
                    "3. Click Re-check hardware (or enable GPU Media Hub later in Nest → Configuration).",
                _ =>
                    "1. Install the latest official GPU vendor driver with Windows Media Foundation hardware H.264 encoding support and reboot.\n" +
                    "2. Ensure the GPU is enabled in Device Manager, then click Re-check hardware."
            };

            return new MediaHubHardwareReport(
                MediaHubHardwareStatus.VendorGpuMissingEncoder,
                HardwareTranscodeSupported: false,
                Summary: $"Not currently supported — {primaryHardwareGpu.Name} has no active hardware H.264 encoder.",
                Detail: $"Detected GPU: {FormatAdapter(primaryHardwareGpu)}, but Windows Media Foundation reported no active hardware H.264 encoder (NVENC, Intel Quick Sync, or AMD AMF).",
                Resolution:
                    "How to resolve:\n" + vendorGuidance + "\n" +
                    "Note: You can still install Nest now — standard zero-knowledge E2E streaming works without GPU transcoding.",
                PrimaryGpuName: primaryHardwareGpu.Name,
                HardwareEncoderName: null,
                DedicatedVideoMemoryBytes: primaryHardwareGpu.DedicatedVideoMemoryBytes);
        }

        if (virtualOrBasic is not null)
        {
            return new MediaHubHardwareReport(
                MediaHubHardwareStatus.VirtualOrBasicAdapter,
                HardwareTranscodeSupported: false,
                Summary: $"Not currently supported — Only a basic or virtual display adapter was detected ({virtualOrBasic.Name}).",
                Detail: "Hardware GPU transcoding requires a physical NVIDIA (NVENC), Intel (Quick Sync), or AMD (AMF) GPU with vendor drivers.",
                Resolution:
                    "How to resolve:\n" +
                    "1. On a physical PC: install your NVIDIA, Intel, or AMD graphics driver (replacing Microsoft Basic Display Adapter) and reboot.\n" +
                    "2. In a VM (Proxmox, Hyper-V, VMware, VirtualBox): pass through a supported GPU (VFIO / Hyper-V DDA / GPU-P) with vendor drivers, or host Nest on a physical PC with a GPU.\n" +
                    "3. Click Re-check hardware once resolved, or continue setup now — zero-knowledge E2E streaming works without a GPU.",
                PrimaryGpuName: virtualOrBasic.Name,
                HardwareEncoderName: null,
                DedicatedVideoMemoryBytes: 0);
        }

        return new MediaHubHardwareReport(
            MediaHubHardwareStatus.NoGpuDetected,
            HardwareTranscodeSupported: false,
            Summary: "Not currently supported — No compatible hardware GPU was detected.",
            Detail: "No physical NVIDIA, Intel, or AMD GPU with hardware H.264 encoding was found on this computer.",
            Resolution:
                "How to resolve:\n" +
                "1. Install an NVIDIA (NVENC), Intel (Quick Sync), or AMD (AMF) GPU with current vendor drivers, or run Nest on a computer with a supported GPU.\n" +
                "2. You can still finish Nest setup now — standard zero-knowledge E2E streaming works without a GPU, and GPU Media Hub can be enabled later in Nest → Configuration.",
            PrimaryGpuName: null,
            HardwareEncoderName: null,
            DedicatedVideoMemoryBytes: 0);
    }

    internal static void SelfTest()
    {
        var rtx = Evaluate(true, [new("NVIDIA GeForce RTX 4060", VendorNvidia, 8UL * 1024 * 1024 * 1024, false)], ["NVIDIA H.264 Encoder MFT"]);
        if (rtx.Status != MediaHubHardwareStatus.Supported || !rtx.HardwareTranscodeSupported || !rtx.Summary.Contains("RTX 4060"))
            throw new InvalidOperationException("Supported RTX 4060 evaluation failed.");

        var mfMissing = Evaluate(false, [new("NVIDIA GeForce RTX 4060", VendorNvidia, 8UL * 1024 * 1024 * 1024, false)], []);
        if (mfMissing.Status != MediaHubHardwareStatus.MediaFoundationMissing || mfMissing.HardwareTranscodeSupported || !mfMissing.Resolution.Contains("Media Feature Pack"))
            throw new InvalidOperationException("MediaFoundationMissing evaluation failed.");

        var nvNoEnc = Evaluate(true, [new("NVIDIA GeForce GT 1030", VendorNvidia, 2UL * 1024 * 1024 * 1024, false)], []);
        if (nvNoEnc.Status != MediaHubHardwareStatus.VendorGpuMissingEncoder || nvNoEnc.HardwareTranscodeSupported || !nvNoEnc.Resolution.Contains("NVENC"))
            throw new InvalidOperationException("NVIDIA missing encoder evaluation failed.");

        var intelNoEnc = Evaluate(true, [new("Intel(R) UHD Graphics 770", VendorIntel, 128UL * 1024 * 1024, false)], []);
        if (intelNoEnc.Status != MediaHubHardwareStatus.VendorGpuMissingEncoder || !intelNoEnc.Resolution.Contains("Quick Sync"))
            throw new InvalidOperationException("Intel missing encoder evaluation failed.");

        var amdNoEnc = Evaluate(true, [new("AMD Radeon RX 6600", VendorAmd, 8UL * 1024 * 1024 * 1024, false)], []);
        if (amdNoEnc.Status != MediaHubHardwareStatus.VendorGpuMissingEncoder || !amdNoEnc.Resolution.Contains("Adrenalin"))
            throw new InvalidOperationException("AMD missing encoder evaluation failed.");

        var basic = Evaluate(true, [new("Microsoft Basic Render Driver", VendorMicrosoft, 0, true)], []);
        if (basic.Status != MediaHubHardwareStatus.VirtualOrBasicAdapter || !basic.Resolution.Contains("VM"))
            throw new InvalidOperationException("VirtualOrBasicAdapter evaluation failed.");

        var none = Evaluate(true, [], []);
        if (none.Status != MediaHubHardwareStatus.NoGpuDetected || none.HardwareTranscodeSupported)
            throw new InvalidOperationException("NoGpuDetected evaluation failed.");
    }

    private static MediaHubGpuAdapter? SelectPrimaryHardwareGpu(IReadOnlyList<MediaHubGpuAdapter> adapters)
    {
        return adapters
            .Where(a => !IsVirtualOrBasicAdapter(a))
            .OrderByDescending(a => a.VendorId == VendorNvidia ? 3 : a.VendorId == VendorAmd ? 2 : a.VendorId == VendorIntel ? 1 : 0)
            .ThenByDescending(a => a.DedicatedVideoMemoryBytes)
            .FirstOrDefault();
    }

    private static bool IsVirtualOrBasicAdapter(MediaHubGpuAdapter adapter)
    {
        if (adapter.IsSoftware || adapter.VendorId == VendorMicrosoft) return true;
        string name = adapter.Name ?? "";
        return name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Microsoft Remote", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || name.Contains("QXL", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VirtIO", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Parallels", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VNC", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Citrix", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatAdapter(MediaHubGpuAdapter adapter)
    {
        if (adapter.DedicatedVideoMemoryBytes >= 256UL * 1024 * 1024)
        {
            double gb = adapter.DedicatedVideoMemoryBytes / (1024.0 * 1024.0 * 1024.0);
            return $"{adapter.Name} ({gb:F1} GB VRAM)";
        }
        return adapter.Name;
    }

    private static List<MediaHubGpuAdapter> EnumerateDxgiAdapters()
    {
        var list = new List<MediaHubGpuAdapter>();
        nint factory = 0;
        try
        {
            Guid iid = DxgiFactory1Id;
            if (CreateDXGIFactory1(&iid, out factory) < 0 || factory == 0) return list;
            for (uint index = 0; index < 16; index++)
            {
                nint adapter = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, index, &adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == 0) break;
                try
                {
                    DxgiAdapterDesc1 desc;
                    if (((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)Slot(adapter, 10))(adapter, &desc) >= 0)
                    {
                        string name = new string(desc.Description, 0, 128).TrimEnd('\0').Trim();
                        if (name.Length > 0)
                        {
                            list.Add(new MediaHubGpuAdapter(
                                name,
                                desc.VendorId,
                                (ulong)desc.DedicatedVideoMemory,
                                (desc.Flags & DxgiAdapterFlagSoftware) != 0));
                        }
                    }
                }
                finally { Marshal.Release(adapter); }
            }
        }
        catch { }
        finally { if (factory != 0) Marshal.Release(factory); }
        return list;
    }

    private static bool TryEnumerateHardwareH264Encoders(out List<string> encoders)
    {
        encoders = [];
        bool comInit = false;
        bool mfStarted = false;
        try
        {
            int comHr = CoInitializeEx(0, 0);
            comInit = comHr >= 0;
            if (MFStartup(0x00020070, 0) < 0 && MFStartup(0x00010070, 0) < 0)
                return false;
            mfStarted = true;

            const uint hardwareMft = 0x04, transcodeOnly = 0x20, sortAndFilter = 0x40;
            var output = new RegisteredType { Major = VideoMajorType, Subtype = H264Subtype };
            nint* matches = null;
            uint count = 0;
            int hr = MFTEnumEx(VideoEncoderCategory, hardwareMft | transcodeOnly | sortAndFilter, null, &output, out matches, out count);
            if (hr < 0 || matches is null) return true;
            try
            {
                for (uint i = 0; i < count; i++)
                {
                    nint activation = matches[i];
                    string? name = ReadFriendlyName(activation);
                    // Verify the MFT activation object actually instantiates (catches stale/unloaded drivers).
                    Guid transformIid = TransformId;
                    nint instance = 0;
                    int actHr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(activation, 33))(activation, &transformIid, &instance);
                    if (actHr >= 0 && instance != 0)
                    {
                        Marshal.Release(instance);
                        encoders.Add(name ?? "Hardware H.264 Encoder MFT");
                    }
                }
            }
            finally
            {
                for (uint i = 0; i < count; i++) Marshal.Release(matches[i]);
                Marshal.FreeCoTaskMem((nint)matches);
            }
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch { return mfStarted; }
        finally
        {
            if (mfStarted) { try { MFShutdown(); } catch { } }
            if (comInit) { try { CoUninitialize(); } catch { } }
        }
    }

    private static string? ReadFriendlyName(nint activation)
    {
        Guid key = FriendlyNameKey;
        nint ptr = 0;
        int length = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int*, int>)Slot(activation, 13))(activation, &key, &ptr, &length);
        try
        {
            return hr >= 0 && ptr != 0 && length is > 0 and <= 128 &&
                Marshal.PtrToStringUni(ptr, length) is { } name && !name.Any(char.IsControl)
                ? name.Trim() : null;
        }
        finally { if (ptr != 0) Marshal.FreeCoTaskMem(ptr); }
    }

    private static nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisteredType { public Guid Major, Subtype; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)] private static extern int CreateDXGIFactory1(Guid* iid, out nint factory);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid category, uint flags, RegisteredType* input,
        RegisteredType* output, out nint* matches, out uint count);
}
