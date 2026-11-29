using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterRemoteDesktop;

// Managed interop for official Microsoft-signed upstream WireGuardNT (wireguard.dll)
// and Windows IP Helper APIs. No custom/unsigned kernel drivers are required.
internal sealed unsafe class WireGuardNtInterop : IDisposable
{
    internal const int InterfaceSize = 80;
    internal const int PeerSize = 136;
    internal const int AllowedIpSize = 24;

    // Pinned SHA-256 digests of approved official WHQL-signed WireGuardNT x64 binaries.
    internal static readonly HashSet<string> PinnedWireGuardDllSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        "D2AD6CE25634776F5067FD9D5750A5E3D2ADD1ADDE98EB1F56A2DF194D0E9CBB" // WireGuardNT 0.10.1 (x64, WireGuard LLC)
    };
    private const string ExpectedSignerSubjectToken = "O=WireGuard LLC";

    private const uint InterfaceFlagHasPrivateKey = 1 << 1;
    private const uint InterfaceFlagHasListenPort = 1 << 2;
    private const uint InterfaceFlagReplacePeers = 1 << 3;

    private const uint PeerFlagHasPublicKey = 1 << 0;
    private const uint PeerFlagHasPersistentKeepalive = 1 << 2;
    private const uint PeerFlagHasEndpoint = 1 << 3;
    private const uint PeerFlagReplaceAllowedIps = 1 << 5;
    private const uint PeerFlagRemove = 1 << 6;

    private const uint AdapterStateDown = 0;
    private const uint AdapterStateUp = 1;

    private readonly IntPtr library;
    private readonly delegate* unmanaged[Stdcall]<char*, char*, Guid*, IntPtr> createAdapter;
    private readonly delegate* unmanaged[Stdcall]<char*, IntPtr> openAdapter;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, void> closeAdapter;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, out ulong, void> getAdapterLuid;
    private readonly delegate* unmanaged[Stdcall]<uint> getRunningDriverVersion;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, uint, int> setAdapterState;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, int> setConfiguration;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, byte*, ref uint, int> getConfiguration;
    private bool disposed;

    internal WireGuardNtInterop(string wireGuardDllPath)
    {
        string full = Path.GetFullPath(wireGuardDllPath);
        VerifyOfficialWireGuardBinary(full);
        library = NativeLibrary.Load(full);
        try
        {
            createAdapter = (delegate* unmanaged[Stdcall]<char*, char*, Guid*, IntPtr>)NativeLibrary.GetExport(library, "WireGuardCreateAdapter");
            openAdapter = (delegate* unmanaged[Stdcall]<char*, IntPtr>)NativeLibrary.GetExport(library, "WireGuardOpenAdapter");
            closeAdapter = (delegate* unmanaged[Stdcall]<IntPtr, void>)NativeLibrary.GetExport(library, "WireGuardCloseAdapter");
            getAdapterLuid = (delegate* unmanaged[Stdcall]<IntPtr, out ulong, void>)NativeLibrary.GetExport(library, "WireGuardGetAdapterLUID");
            getRunningDriverVersion = (delegate* unmanaged[Stdcall]<uint>)NativeLibrary.GetExport(library, "WireGuardGetRunningDriverVersion");
            setAdapterState = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)NativeLibrary.GetExport(library, "WireGuardSetAdapterState");
            setConfiguration = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, int>)NativeLibrary.GetExport(library, "WireGuardSetConfiguration");
            getConfiguration = (delegate* unmanaged[Stdcall]<IntPtr, byte*, ref uint, int>)NativeLibrary.GetExport(library, "WireGuardGetConfiguration");
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    internal IntPtr OpenOrCreateAdapter(string name, Guid? requestedGuid = null)
    {
        fixed (char* namePtr = name)
        fixed (char* typePtr = "BiRD-WireGuard")
        {
            IntPtr existing = openAdapter(namePtr);
            if (existing != IntPtr.Zero) return existing;
            Guid guid = requestedGuid ?? Guid.Empty;
            IntPtr created = createAdapter(namePtr, typePtr, requestedGuid.HasValue ? &guid : null);
            if (created == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to create WireGuard adapter '{name}'.");
            return created;
        }
    }

    internal void CloseAdapter(IntPtr adapter)
    {
        if (adapter != IntPtr.Zero) closeAdapter(adapter);
    }

    internal ulong GetAdapterLuid(IntPtr adapter)
    {
        getAdapterLuid(adapter, out ulong luid);
        return luid;
    }

    internal uint GetRunningDriverVersion() => getRunningDriverVersion();

    internal void SetAdapterUp(IntPtr adapter, bool up)
    {
        if (setAdapterState(adapter, up ? AdapterStateUp : AdapterStateDown) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WireGuardSetAdapterState failed.");
    }

    internal void ApplyConfiguration(IntPtr adapter, byte[] ioctlPayload)
    {
        fixed (byte* ptr = ioctlPayload)
        {
            if (setConfiguration(adapter, ptr, (uint)ioctlPayload.Length) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WireGuardSetConfiguration failed.");
        }
    }

    internal byte[] ReadConfiguration(IntPtr adapter)
    {
        uint size = 4096;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            byte[] buffer = new byte[size];
            fixed (byte* ptr = buffer)
            {
                if (getConfiguration(adapter, ptr, ref size) != 0)
                    return buffer[..(int)size];
                int err = Marshal.GetLastWin32Error();
                if (err != 234) // ERROR_MORE_DATA
                    throw new Win32Exception(err, "WireGuardGetConfiguration failed.");
            }
        }
        throw new IOException("WireGuardGetConfiguration buffer growth exceeded limit.");
    }

    // Builds exact upstream WireGuardNT WG_IOCTL_INTERFACE + WG_IOCTL_PEER + WG_IOCTL_ALLOWED_IP payload.
    internal static byte[] BuildConfigurationPayload(ushort listenPort, ReadOnlySpan<byte> privateKey, WireGuardPeerSpec[] peers, bool replacePeers = true)
    {
        _ = WireGuardConfig.ValidatePort(listenPort, nameof(listenPort));
        if (privateKey.Length != 32) throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey));

        int totalSize = InterfaceSize + peers.Length * (PeerSize + AllowedIpSize);
        byte[] buffer = new byte[totalSize];
        var span = buffer.AsSpan();

        // WG_IOCTL_INTERFACE (80 bytes, ALIGNED(8), exact wireguard.h layout):
        //   0: Flags (uint32)
        //   4: ListenPort (uint16)
        //   6: PrivateKey (32 bytes, align 1)
        //  38: PublicKey (32 bytes, align 1)
        //  70: padding (2 bytes before DWORD)
        //  72: PeersCount (uint32)
        //  76: padding (4 bytes for ALIGNED(8))
        uint ifaceFlags = InterfaceFlagHasPrivateKey | InterfaceFlagHasListenPort | (replacePeers ? InterfaceFlagReplacePeers : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), ifaceFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), listenPort);
        privateKey.CopyTo(span.Slice(6, 32));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(72, 4), (uint)peers.Length);

        int offset = InterfaceSize;
        foreach (var peer in peers)
        {
            var peerSpan = span.Slice(offset, PeerSize);
            uint peerFlags = PeerFlagHasPublicKey | PeerFlagReplaceAllowedIps;
            bool hasEndpoint = peer.EndpointHost is not null && TryWriteEndpoint(peerSpan.Slice(76, 28), peer.EndpointHost, peer.EndpointPort);
            if (hasEndpoint)
            {
                peerFlags |= PeerFlagHasEndpoint;
                if (peer.PersistentKeepaliveSeconds > 0) peerFlags |= PeerFlagHasPersistentKeepalive;
            }
            else if (peer.EndpointHost is null && peer.PersistentKeepaliveSeconds > 0)
            {
                peerFlags |= PeerFlagHasPersistentKeepalive;
            }

            // WG_IOCTL_PEER (136 bytes, 8-byte aligned):
            //   0: Flags (uint32)
            //   4: Reserved (uint32)
            //   8: PublicKey (32)
            //  40: PresharedKey (32)
            //  72: PersistentKeepalive (uint16)
            //  74: padding (2)
            //  76: Endpoint SOCKADDR_INET (28 bytes)
            // 104: TxBytes (uint64)
            // 112: RxBytes (uint64)
            // 120: LastHandshake (uint64 FILETIME)
            // 128: AllowedIPsCount (uint32)
            // 132: padding (4)
            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(0, 4), peerFlags);
            WireGuardConfig.DecodeKey32(peer.PublicKey).CopyTo(peerSpan.Slice(8, 32));
            BinaryPrimitives.WriteUInt16LittleEndian(peerSpan.Slice(72, 2),
                (peerFlags & PeerFlagHasPersistentKeepalive) != 0 ? peer.PersistentKeepaliveSeconds : (ushort)0);

            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(128, 4), 1); // 1 exact /32 AllowedIP per peer
            offset += PeerSize;

            // WG_IOCTL_ALLOWED_IP (24 bytes, 8-byte aligned):
            //   0: Address (16 bytes: IN_ADDR at [0..4] or IN6_ADDR at [0..16])
            //  16: AddressFamily (uint16: AF_INET=2, AF_INET6=23)
            //  18: Cidr (byte)
            //  19: padding (5)
            var ipSpan = span.Slice(offset, AllowedIpSize);
            string bare = peer.AllowedIpv4.EndsWith("/32", StringComparison.Ordinal) ? peer.AllowedIpv4[..^3] : peer.AllowedIpv4;
            IPAddress.Parse(bare).GetAddressBytes().CopyTo(ipSpan.Slice(0, 4));
            BinaryPrimitives.WriteUInt16LittleEndian(ipSpan.Slice(16, 2), 2); // AF_INET
            ipSpan[18] = 32;
            offset += AllowedIpSize;
        }

        return buffer;
    }

    // Builds an incremental WG_IOCTL_INTERFACE payload (Flags=0, no InterfaceFlagReplacePeers) so adding,
    // updating, or removing individual peers never tears down existing WireGuard handshakes or roamed NAT endpoints.
    internal static byte[] BuildIncrementalPeersPayload(
        (WireGuardPeerSpec Peer, bool IncludeEndpoint)[] upsertPeers,
        string[] removePublicKeys)
    {
        int totalPeers = upsertPeers.Length + removePublicKeys.Length;
        int totalSize = InterfaceSize + removePublicKeys.Length * PeerSize + upsertPeers.Length * (PeerSize + AllowedIpSize);
        byte[] buffer = new byte[totalSize];
        var span = buffer.AsSpan();

        // WG_IOCTL_INTERFACE with Flags = 0 (preserve private key, listen port, and all untouched peers)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(72, 4), (uint)totalPeers);

        int offset = InterfaceSize;
        foreach (string removeKey in removePublicKeys)
        {
            var peerSpan = span.Slice(offset, PeerSize);
            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(0, 4), PeerFlagHasPublicKey | PeerFlagRemove);
            WireGuardConfig.DecodeKey32(removeKey).CopyTo(peerSpan.Slice(8, 32));
            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(128, 4), 0u);
            offset += PeerSize;
        }

        foreach (var (peer, includeEndpoint) in upsertPeers)
        {
            var peerSpan = span.Slice(offset, PeerSize);
            uint peerFlags = PeerFlagHasPublicKey | PeerFlagReplaceAllowedIps;
            bool wroteEndpoint = includeEndpoint && peer.EndpointHost is not null &&
                TryWriteEndpoint(peerSpan.Slice(76, 28), peer.EndpointHost, peer.EndpointPort);
            if (wroteEndpoint)
                peerFlags |= PeerFlagHasEndpoint;
            if (peer.PersistentKeepaliveSeconds > 0)
                peerFlags |= PeerFlagHasPersistentKeepalive;

            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(0, 4), peerFlags);
            WireGuardConfig.DecodeKey32(peer.PublicKey).CopyTo(peerSpan.Slice(8, 32));
            BinaryPrimitives.WriteUInt16LittleEndian(peerSpan.Slice(72, 2),
                (peerFlags & PeerFlagHasPersistentKeepalive) != 0 ? peer.PersistentKeepaliveSeconds : (ushort)0);
            BinaryPrimitives.WriteUInt32LittleEndian(peerSpan.Slice(128, 4), 1u);
            offset += PeerSize;

            var ipSpan = span.Slice(offset, AllowedIpSize);
            string bare = peer.AllowedIpv4.Trim();
            if (bare.EndsWith("/32", StringComparison.Ordinal)) bare = bare[..^3];
            IPAddress.Parse(bare).GetAddressBytes().CopyTo(ipSpan.Slice(0, 4));
            BinaryPrimitives.WriteUInt16LittleEndian(ipSpan.Slice(16, 2), 2); // AF_INET
            ipSpan[18] = 32;
            offset += AllowedIpSize;
        }

        return buffer;
    }

    internal static (ushort ListenPort, string PublicKey, WireGuardPeerStatus[] Peers) ParseConfigurationPayload(ReadOnlySpan<byte> data)
    {
        if (data.Length < InterfaceSize) throw new InvalidDataException("WireGuard configuration buffer too short.");
        ushort listenPort = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        string publicKey = Convert.ToBase64String(data.Slice(38, 32));
        uint peerCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(72, 4));
        if (peerCount > 4096) throw new InvalidDataException("Unexpected WireGuard peer count.");

        var peers = new List<WireGuardPeerStatus>((int)peerCount);
        int offset = InterfaceSize;
        for (uint i = 0; i < peerCount; i++)
        {
            if (offset + PeerSize > data.Length) throw new InvalidDataException("Truncated WireGuard peer entry.");
            var p = data.Slice(offset, PeerSize);
            string peerKey = Convert.ToBase64String(p.Slice(8, 32));
            string? endpoint = ReadEndpoint(p.Slice(76, 28));
            ulong tx = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(104, 8));
            ulong rx = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(112, 8));
            long handshakeFileTime = BinaryPrimitives.ReadInt64LittleEndian(p.Slice(120, 8));
            DateTimeOffset? handshake = handshakeFileTime > 0 ? DateTimeOffset.FromFileTime(handshakeFileTime) : null;
            uint allowedCount = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(128, 4));
            offset += PeerSize;

            var allowed = new List<string>((int)Math.Min(allowedCount, 64));
            for (uint j = 0; j < allowedCount; j++)
            {
                if (offset + AllowedIpSize > data.Length) throw new InvalidDataException("Truncated WireGuard AllowedIP entry.");
                var a = data.Slice(offset, AllowedIpSize);
                ushort af = BinaryPrimitives.ReadUInt16LittleEndian(a.Slice(16, 2));
                byte cidr = a[18];
                if (af == 2) allowed.Add($"{new IPAddress(a.Slice(0, 4))}/{cidr}");
                else if (af == 23) allowed.Add($"{new IPAddress(a.Slice(0, 16))}/{cidr}");
                offset += AllowedIpSize;
            }
            peers.Add(new WireGuardPeerStatus(peerKey, endpoint, handshake, rx, tx, allowed.ToArray()));
        }
        return (listenPort, publicKey, peers.ToArray());
    }

    internal static void AssignIpv4Address(ulong adapterLuid, IPAddress address, byte prefixLength = 16)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("IPv4 address required.", nameof(address));
        InitializeUnicastIpAddressEntry(out var row);
        row.InterfaceLuid = adapterLuid;
        row.AddressFamily = 2; // AF_INET
        row.Ipv4Address = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
        row.OnLinkPrefixLength = prefixLength;
        row.DadState = 4; // IpDadStatePreferred
        uint status = CreateUnicastIpAddressEntry(ref row);
        if (status != 0 && status != 5010) // NO_ERROR or ERROR_OBJECT_ALREADY_EXISTS
            throw new Win32Exception((int)status, $"CreateUnicastIpAddressEntry failed for {address}/{prefixLength}.");
    }

    internal static void RemoveIpv4Address(ulong adapterLuid, IPAddress address)
    {
        InitializeUnicastIpAddressEntry(out var row);
        row.InterfaceLuid = adapterLuid;
        row.AddressFamily = 2;
        row.Ipv4Address = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
        _ = DeleteUnicastIpAddressEntry(ref row);
    }

    private static bool TryWriteEndpoint(Span<byte> sockAddrInet, string host, ushort port)
    {
        _ = WireGuardConfig.ValidatePort(port);
        IPAddress? ip;
        if (IPAddress.TryParse(host, out var parsed))
        {
            ip = parsed;
        }
        else
        {
            try
            {
                ip = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return false;
            }
        }
        if (ip is null) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(sockAddrInet.Slice(0, 2), 2); // AF_INET
            BinaryPrimitives.WriteUInt16BigEndian(sockAddrInet.Slice(2, 2), port);
            ip.GetAddressBytes().CopyTo(sockAddrInet.Slice(4, 4));
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(sockAddrInet.Slice(0, 2), 23); // AF_INET6
            BinaryPrimitives.WriteUInt16BigEndian(sockAddrInet.Slice(2, 2), port);
            ip.GetAddressBytes().CopyTo(sockAddrInet.Slice(8, 16));
        }
        return true;
    }

    private static string? ReadEndpoint(ReadOnlySpan<byte> sockAddrInet)
    {
        ushort af = BinaryPrimitives.ReadUInt16LittleEndian(sockAddrInet.Slice(0, 2));
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(sockAddrInet.Slice(2, 2));
        if (af == 2 && port != 0)
            return $"{new IPAddress(sockAddrInet.Slice(4, 4))}:{port}";
        if (af == 23 && port != 0)
            return $"[{new IPAddress(sockAddrInet.Slice(8, 16))}]:{port}";
        return null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        NativeLibrary.Free(library);
    }

    internal static void VerifyOfficialWireGuardBinary(string fullPath)
    {
        EmbeddedSsh.RejectReparseAncestors(fullPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Official signed wireguard.dll was not found.", fullPath);

        string sha256;
        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            sha256 = Convert.ToHexString(SHA256.HashData(stream));
        if (!PinnedWireGuardDllSha256.Contains(sha256))
            throw new UnauthorizedAccessException($"wireguard.dll SHA-256 '{sha256}' does not match an approved official WireGuardNT release.");

        int trustStatus = VerifyAuthenticodeSignature(fullPath, out string? signerSubject);
        if (trustStatus != 0)
            throw new UnauthorizedAccessException($"wireguard.dll Authenticode verification failed (0x{trustStatus:X8}).");
        if (signerSubject is null || !signerSubject.Contains(ExpectedSignerSubjectToken, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"wireguard.dll signer '{signerSubject ?? "unknown"}' is not '{ExpectedSignerSubjectToken}'.");
    }

    private static int VerifyAuthenticodeSignature(string filePath, out string? signerSubject)
    {
        signerSubject = null;
        Guid actionId = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE (supports airgapped/offline LAN hosts)
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1,          // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000080 | 0x00000010 // WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
            };

            int status = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            try
            {
                if (status == 0 && trustData.hWVTStateData != IntPtr.Zero)
                    signerSubject = TryReadAuthenticodeSignerSubject(trustData.hWVTStateData);
            }
            finally
            {
                trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                _ = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            }
            return status;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    private static string? TryReadAuthenticodeSignerSubject(IntPtr stateData)
    {
        IntPtr provData = WTHelperProvDataFromStateData(stateData);
        if (provData == IntPtr.Zero) return null;
        IntPtr signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
        if (signer == IntPtr.Zero) return null;
        IntPtr provCert = WTHelperGetProvCertFromChain(signer, 0);
        if (provCert == IntPtr.Zero) return null;
        // CRYPT_PROVIDER_CERT: cbStruct (uint, offset 0, padded to 8 on x64), pCert (IntPtr, offset 8 on x64 / 4 on x86)
        IntPtr certContext = Marshal.ReadIntPtr(provCert, IntPtr.Size);
        if (certContext == IntPtr.Zero) return null;
        using var cert = new X509Certificate2(certContext);
        return cert.Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        internal uint cbStruct;
        internal IntPtr pcwszFilePath;
        internal IntPtr hFile;
        internal IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        internal uint cbStruct;
        internal IntPtr pPolicyCallbackData;
        internal IntPtr pSIPClientData;
        internal uint dwUIChoice;
        internal uint fdwRevocationChecks;
        internal uint dwUnionChoice;
        internal IntPtr pFile;
        internal uint dwStateAction;
        internal IntPtr hWVTStateData;
        internal IntPtr pwszURLReference;
        internal uint dwProvFlags;
        internal uint dwUIContext;
        internal IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct MibUnicastIpAddressRow
    {
        [FieldOffset(0)] internal ushort AddressFamily;
        [FieldOffset(4)] internal uint Ipv4Address;
        [FieldOffset(32)] internal ulong InterfaceLuid;
        [FieldOffset(40)] internal uint InterfaceIndex;
        [FieldOffset(44)] internal uint PrefixOrigin;
        [FieldOffset(48)] internal uint SuffixOrigin;
        [FieldOffset(52)] internal uint ValidLifetime;
        [FieldOffset(56)] internal uint PreferredLifetime;
        [FieldOffset(60)] internal byte OnLinkPrefixLength;
        [FieldOffset(61)] internal byte SkipAsSource;
        [FieldOffset(64)] internal uint DadState;
        [FieldOffset(68)] internal uint ScopeId;
        [FieldOffset(72)] internal long CreationTimeStamp;
    }

    [DllImport("iphlpapi.dll")] private static extern void InitializeUnicastIpAddressEntry(out MibUnicastIpAddressRow row);
    [DllImport("iphlpapi.dll")] private static extern uint CreateUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);
    [DllImport("iphlpapi.dll")] private static extern uint DeleteUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);
}
