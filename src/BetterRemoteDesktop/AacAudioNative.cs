using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Shared IMFTransform, IMFAttributes and IMFSample operations. Vtable slots follow mftransform.h and mfobjects.h.
internal static unsafe class AacAudioNative
{
    private static readonly Guid Transform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    internal static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    internal static readonly Guid Aac = new("00001610-0000-0010-8000-00aa00389b71");
    internal static readonly Guid ChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    internal static readonly Guid SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    internal static readonly Guid AverageBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    internal static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    internal static readonly Guid UserData = new("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");
    internal const int NeedInput = unchecked((int)0xc00d6d72);
    internal const int StreamChange = unchecked((int)0xc00d6d61);

    internal sealed class Lifetime : IDisposable
    {
        private nint cookie;
        private bool started;

        internal Lifetime()
        {
            Check(CoIncrementMTAUsage(out cookie), "Open AAC COM apartment");
            try
            {
                using var apartment = new Apartment();
                Check(MFStartup(0x00020070, 0), "Start Media Foundation");
                started = true;
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (started) { _ = MFShutdown(); started = false; }
            if (cookie != 0) { _ = CoDecrementMTAUsage(cookie); cookie = 0; }
        }
    }

    internal readonly struct Apartment : IDisposable
    {
        private readonly bool initialized;

        public Apartment()
        {
            int result = CoInitializeEx(0, 0);
            if (result != unchecked((int)0x80010106)) Check(result, "Initialize AAC COM apartment");
            initialized = result >= 0;
        }

        public void Dispose() { if (initialized) CoUninitialize(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Output { internal int StreamId; internal nint Sample; internal int Status; internal nint Events; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OutputInfo { internal int Flags, Size, Alignment; }

    internal static nint OpenTransform(Guid clsid)
    {
        var iid = Transform;
        Check(CoCreateInstance(&clsid, 0, 1, &iid, out nint instance), "Open AAC transform");
        return instance;
    }

    internal static nint CreateMediaType(Guid subtype, int sampleRate = AacAudio.Rate)
    {
        Check(MFCreateMediaType(out nint media), "Create AAC media type");
        try
        {
            SetGuid(media, MajorType, Audio);
            SetGuid(media, Subtype, subtype);
            SetUInt(media, ChannelCount, AacAudio.Channels);
            SetUInt(media, SamplesPerSecond, sampleRate);
            SetUInt(media, BitsPerSample, 16);
            return media;
        }
        catch { Release(ref media); throw; }
    }

    internal static nint MakeSample(int capacity, out nint buffer)
    {
        Check(MFCreateSample(out nint sample), "Create AAC sample");
        buffer = 0;
        try
        {
            Check(MFCreateMemoryBuffer(capacity, out buffer), "Create AAC buffer");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer), "Attach AAC buffer");
            return sample;
        }
        catch
        {
            Release(ref buffer);
            Release(ref sample);
            throw;
        }
    }

    internal static void SetType(nint transform, nint media, bool output) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, output ? 16 : 15))
            (transform, 0, media, 0), output ? "Set AAC output format" : "Set AAC input format");

    internal static void Message(nint transform, int message) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int, nuint, int>)Slot(transform, 23))(transform, message, 0), "Send AAC transform message");

    internal static void SetSampleTime(nint sample, long timestamp, long duration)
    {
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 36))(sample, timestamp), "Set AAC timestamp");
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 38))(sample, duration), "Set AAC duration");
    }

    internal static void SetBufferLength(nint buffer, int length) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(buffer, 6))(buffer, length), "Set AAC buffer length");

    internal static void WriteBuffer(nint buffer, ReadOnlySpan<byte> bytes)
    {
        byte* data;
        int capacity;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, int*, int*, int>)Slot(buffer, 3))(buffer, &data, &capacity, null), "Lock AAC input");
        try { bytes.CopyTo(new Span<byte>(data, capacity)); }
        finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(buffer, 4))(buffer), "Unlock AAC input"); }
        SetBufferLength(buffer, bytes.Length);
    }

    internal static byte[] ReadBuffer(nint buffer, int maxLength)
    {
        byte* data;
        int size;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, int*, int*, int>)Slot(buffer, 3))(buffer, &data, null, &size), "Lock AAC output");
        try
        {
            if (size < 1 || size > maxLength) throw new InvalidDataException("Unexpected AAC buffer size.");
            return new ReadOnlySpan<byte>(data, size).ToArray();
        }
        finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(buffer, 4))(buffer), "Unlock AAC output"); }
    }

    internal static byte[] ReadSample(nint sample, int maxLength)
    {
        nint buffer;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(sample, 41))(sample, &buffer), "Get contiguous AAC buffer");
        try { return ReadBuffer(buffer, maxLength); }
        finally { Release(ref buffer); }
    }

    internal static void SetGuid(nint attributes, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(attributes, 24))(attributes, &key, &value), "Set AAC GUID");

    internal static void SetUInt(nint attributes, Guid key, int value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int, int>)Slot(attributes, 21))(attributes, &key, value), "Set AAC integer");

    internal static int GetUInt(nint attributes, Guid key)
    {
        int value;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int*, int>)Slot(attributes, 7))(attributes, &key, &value), "Get AAC integer");
        return value;
    }

    internal static byte[] GetBlob(nint attributes, Guid key)
    {
        int size;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int*, int>)Slot(attributes, 14))(attributes, &key, &size), "Get AAC config size");
        if (size < 1 || size > 4096) throw new InvalidDataException("Unexpected AAC config size.");
        var bytes = new byte[size];
        fixed (byte* data = bytes)
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int, int*, int>)Slot(attributes, 15))
                (attributes, &key, data, size, null), "Get AAC config");
        return bytes;
    }

    internal static void SetBlob(nint attributes, Guid key, ReadOnlySpan<byte> value)
    {
        fixed (byte* data = value)
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int, int>)Slot(attributes, 26))
                (attributes, &key, data, value.Length), "Set AAC config");
    }

    internal static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    internal static void Release(ref nint instance)
    {
        if (instance == 0) return;
        Marshal.Release(instance);
        instance = 0;
    }

    internal static void Check(int hr, string operation)
    {
        if (hr < 0) throw new COMException($"{operation} failed (0x{hr:X8}).", hr);
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoIncrementMTAUsage(out nint cookie);
    [DllImport("ole32.dll")] private static extern int CoDecrementMTAUsage(nint cookie);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, nint outer, int context, Guid* iid, out nint instance);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out nint sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(int capacity, out nint buffer);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint media);
}
