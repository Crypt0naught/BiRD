using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

// Native unlimited (>4 GB, 64-bit) Windows Explorer drive mount using Windows Cloud Files API (CfApi)
// + DefineDosDevice (per-user drive letter, zero admin rights, zero kernel drivers, zero WebClient).
public sealed class CloudDriveMount : IDisposable
{
    private const uint CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT = 0x00000002;
    private const uint CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO = 0x00000002;
    private const uint CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH = 0x00000004;

    private const uint CF_CALLBACK_TYPE_FETCH_DATA = 0;
    private const uint CF_CALLBACK_TYPE_CANCEL_FETCH_DATA = 2;
    private const uint CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS = 3;
    private const uint CF_CALLBACK_TYPE_NONE = 0xFFFFFFFF;

    private const uint CF_OPERATION_TYPE_TRANSFER_DATA = 0;
    private const uint CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS = 4;

    private const uint CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION = 0x00000001;
    private const uint CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC = 0x00000002;
    private const uint CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION = 0x00000002;

    private const uint CF_OPEN_FILE_FLAG_EXCLUSIVE = 0x00000001;
    private const uint CF_OPEN_FILE_FLAG_WRITE_ACCESS = 0x00000002;
    private const uint CF_UPDATE_FLAG_MARK_IN_SYNC = 0x00000002;
    private const uint CF_UPDATE_FLAG_DEHYDRATE = 0x00000004;
    private const uint CF_UPDATE_FLAG_DISABLE_ON_DEMAND_POPULATION = 0x00000010;

    private const int STATUS_SUCCESS = 0;
    private const int STATUS_UNSUCCESSFUL = unchecked((int)0xC0000001);
    private const int STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE = unchecked((int)0x80070188);

    private const uint DDD_REMOVE_DEFINITION = 0x00000002;
    private const uint DDD_EXACT_MATCH_ON_REMOVE = 0x00000004;

    private const int FileAttributeRecallOnDataAccess = 0x00400000;
    private const int FileAttributeRecallOnOpen = 0x00040000;
    private const int HydrationChunkBytes = 1024 * 1024; // 1 MiB (exact multiple of 4096)

    public Guid ResourceId { get; }
    public string HostName { get; }
    public string ShareName { get; }
    public bool ReadWrite { get; }
    public char DriveLetter { get; }
    public string DriveRoot => $"{DriveLetter}:\\";
    public string LocalSyncRootPath { get; }
    public BiRDShareClient Client { get; }

    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> activeTransfers = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> recentHydratedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> recentRemoteSyncedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> recentLocalMutations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pendingUploads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> populatedDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim remoteSyncGate = new(1, 1);

    // Keep callback delegates rooted for the lifetime of CfConnectSyncRoot!
    private readonly CfCallbackDelegate fetchDataDelegate;
    private readonly CfCallbackDelegate cancelFetchDataDelegate;
    private readonly CfCallbackDelegate fetchPlaceholdersDelegate;

    private long connectionKey;
    private bool syncRootRegistered;
    private bool driveMapped;
    private FileSystemWatcher? watcher;
    private FileStream? mountLockStream;
    private string? mountLockPath;
    private bool disposed;

    private CloudDriveMount(
        Guid resourceId,
        string hostName,
        string shareName,
        bool readWrite,
        char driveLetter,
        string localSyncRootPath,
        BiRDShareClient client)
    {
        ResourceId = resourceId;
        HostName = hostName;
        ShareName = shareName;
        ReadWrite = readWrite;
        DriveLetter = char.ToUpperInvariant(driveLetter);
        LocalSyncRootPath = localSyncRootPath;
        Client = client;

        fetchDataDelegate = OnFetchData;
        cancelFetchDataDelegate = OnCancelFetchData;
        fetchPlaceholdersDelegate = OnFetchPlaceholders;
    }

    public static CloudDriveMount Mount(
        Guid resourceId,
        string hostName,
        string shareName,
        string baseUrl,
        bool readWrite,
        char driveLetter)
    {
        driveLetter = char.ToUpperInvariant(driveLetter);
        if (driveLetter is < 'D' or > 'Z')
            throw new ArgumentOutOfRangeException(nameof(driveLetter), "Choose a drive letter between D and Z.");
        if (Directory.Exists($"{driveLetter}:\\"))
            throw new IOException($"Drive {driveLetter}: is already in use.");

        string mountsRoot = GetMountsRootDirectory();
        Directory.CreateDirectory(mountsRoot);
        string safeName = SanitizeFolderName($"{hostName}_{shareName}_{driveLetter}");
        if (safeName.Length > 31) safeName = safeName[..31];
        string syncRoot = Path.Combine(mountsRoot, $"{safeName}_{Guid.NewGuid():N}");
        string lockPath = syncRoot + ".lock";
        FileStream? lockStream = null;
        try
        {
            // Acquire the mount lockfile BEFORE creating syncRoot so concurrent CleanupStaleMounts()
            // cannot observe an unlocked newly-created mount directory.
            lockStream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            Directory.CreateDirectory(syncRoot);
        }
        catch
        {
            try { lockStream?.Dispose(); } catch { }
            try { if (File.Exists(lockPath)) File.Delete(lockPath); } catch { }
            try { if (Directory.Exists(syncRoot)) Directory.Delete(syncRoot, recursive: true); } catch { }
            throw;
        }

        var client = new BiRDShareClient(baseUrl, shareName, readWrite);
        var mount = new CloudDriveMount(resourceId, hostName, shareName, readWrite, driveLetter, syncRoot, client)
        {
            mountLockStream = lockStream,
            mountLockPath = lockPath
        };
        try
        {
            mount.Start();
            return mount;
        }
        catch
        {
            mount.Dispose();
            throw;
        }
    }

    public static string GetMountsRootDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BiRD", "Mounts");

    public static IReadOnlyList<char> GetAvailableDriveLetters()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        var available = new List<char>();
        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!used.Contains(c)) available.Add(c);
        }
        return available;
    }

    public static void CleanupStaleMounts()
    {
        try
        {
            string root = GetMountsRootDirectory();
            if (!Directory.Exists(root)) return;
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                string lockPath = dir + ".lock";
                if (File.Exists(lockPath))
                {
                    // Skip any sync root actively held by another running BiRD or CRS process.
                    try
                    {
                        using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (IOException)
                    {
                        continue;
                    }
                    try { File.Delete(lockPath); } catch { }
                }
                try { CfUnregisterSyncRoot(dir); } catch { }
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
            // Second pass: sweep unlocked orphan *.lock files whose mount directory is already gone.
            foreach (string lockPath in Directory.EnumerateFiles(root, "*.lock"))
            {
                string dir = lockPath[..^".lock".Length];
                if (Directory.Exists(dir)) continue;
                try
                {
                    using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    continue;
                }
                try { File.Delete(lockPath); } catch { }
            }
        }
        catch { }
    }

    private void Start()
    {
        byte[] rootIdBytes = Encoding.UTF8.GetBytes($"BiRD:{ResourceId:N}");
        IntPtr rootIdPtr = Marshal.AllocHGlobal(rootIdBytes.Length);
        try
        {
            Marshal.Copy(rootIdBytes, 0, rootIdPtr, rootIdBytes.Length);
            var reg = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = "BiRD",
                ProviderVersion = "1.0",
                SyncRootIdentity = rootIdPtr,
                SyncRootIdentityLength = (uint)rootIdBytes.Length,
                FileIdentity = IntPtr.Zero,
                FileIdentityLength = 0,
                ProviderId = ResourceId == Guid.Empty ? Guid.NewGuid() : ResourceId
            };
            var pol = new CF_SYNC_POLICIES
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new CF_HYDRATION_POLICY { Primary = 1, Modifier = 0 }, // CF_HYDRATION_POLICY_PROGRESSIVE
                Population = new CF_POPULATION_POLICY { Primary = 2, Modifier = 0 }, // CF_POPULATION_POLICY_FULL (on-demand full dir)
                InSync = 0,
                HardLink = 0,
                PlaceholderManagement = 0
            };

            int hr = CfRegisterSyncRoot(LocalSyncRootPath, ref reg, ref pol, CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            syncRootRegistered = true;
        }
        finally
        {
            Marshal.FreeHGlobal(rootIdPtr);
        }

        var callbacks = new CF_CALLBACK_REGISTRATION[]
        {
            new() { Type = CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = fetchPlaceholdersDelegate },
            new() { Type = CF_CALLBACK_TYPE_FETCH_DATA, Callback = fetchDataDelegate },
            new() { Type = CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = cancelFetchDataDelegate },
            new() { Type = CF_CALLBACK_TYPE_NONE, Callback = null }
        };

        int connectHr = CfConnectSyncRoot(
            LocalSyncRootPath,
            callbacks,
            IntPtr.Zero,
            CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO | CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            out connectionKey);
        if (connectHr < 0) Marshal.ThrowExceptionForHR(connectHr);

        if (!DefineDosDeviceW(0, $"{DriveLetter}:", LocalSyncRootPath))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not map drive {DriveLetter}:.");
        driveMapped = true;

        // Populate top-level root placeholders immediately via CfCreatePlaceholders so the root is ready
        // and every child folder is registered as a genuine on-demand CfApi placeholder directory!
        PopulateRootPlaceholders();
        populatedDirs[""] = 1;

        if (ReadWrite)
            StartWriteBackWatcher();

        StartRemoteSyncLoop();
    }

    private void PopulateRootPlaceholders()
    {
        var listing = Client.ListDirectoryAsync("", lifetimeCts.Token).GetAwaiter().GetResult();
        if (listing.Entries.Count == 0) return;

        var allocatedPtrs = new List<IntPtr>();
        try
        {
            IntPtr arrayPtr = BuildPlaceholderArray("", listing.Entries, allocatedPtrs, out int safeCount);
            if (safeCount == 0) return;
            int hr = CfCreatePlaceholders(LocalSyncRootPath, arrayPtr, (uint)safeCount, 0, out _);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            foreach (var ptr in allocatedPtrs)
                Marshal.FreeHGlobal(ptr);
        }
    }

    private IntPtr BuildPlaceholderArray(string parentRelPath, IReadOnlyList<BiRDShareEntry> entries, List<IntPtr> allocatedPtrs, out int safeCount)
    {
        var safeEntries = entries.Where(e => BiRDShareClient.IsSafeEntryName(e.Name)).ToList();
        safeCount = safeEntries.Count;
        if (safeCount == 0) return IntPtr.Zero;
        int structSize = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
        IntPtr arrayPtr = Marshal.AllocHGlobal(structSize * safeCount);
        allocatedPtrs.Add(arrayPtr);

        for (int i = 0; i < safeCount; i++)
        {
            var e = safeEntries[i];
            string childRel = BiRDShareClient.CombineRelativePath(parentRelPath, e.Name);
            byte[] idBytes = Encoding.UTF8.GetBytes(childRel);
            IntPtr idPtr = Marshal.AllocHGlobal(idBytes.Length);
            Marshal.Copy(idBytes, 0, idPtr, idBytes.Length);
            allocatedPtrs.Add(idPtr);

            IntPtr namePtr = Marshal.StringToHGlobalUni(e.Name);
            allocatedPtrs.Add(namePtr);

            long modFileTime = ToSafeFileTime(e.ModifiedUtc);
            long creFileTime = ToSafeFileTime(e.CreatedUtc);
            uint attrs = e.IsDirectory
                ? (uint)FileAttributes.Directory
                : (uint)(ReadWrite ? FileAttributes.Normal : FileAttributes.ReadOnly);
            uint flags = e.IsDirectory
                ? CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC
                : CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC | CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION;

            var info = new CF_PLACEHOLDER_CREATE_INFO
            {
                RelativeFileName = namePtr,
                FsMetadata = new CF_FS_METADATA
                {
                    BasicInfo = new FILE_BASIC_INFO
                    {
                        CreationTime = creFileTime,
                        LastAccessTime = modFileTime,
                        LastWriteTime = modFileTime,
                        ChangeTime = modFileTime,
                        FileAttributes = attrs
                    },
                    FileSize = e.IsDirectory ? 0 : e.Size
                },
                FileIdentity = idPtr,
                FileIdentityLength = (uint)idBytes.Length,
                Flags = flags
            };
            Marshal.StructureToPtr(info, IntPtr.Add(arrayPtr, i * structSize), fDeleteOld: false);
        }
        return arrayPtr;
    }

    private readonly object lifetimeGate = new();

    private CancellationTokenSource? TryCreateLinkedLifetimeCts()
    {
        lock (lifetimeGate)
        {
            if (disposed) return null;
            return CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token);
        }
    }

    private void OnFetchPlaceholders(in CF_CALLBACK_INFO callbackInfo, in CF_CALLBACK_PARAMETERS callbackParameters)
    {
        long connKey = callbackInfo.ConnectionKey;
        long transferKey = callbackInfo.TransferKey;
        try
        {
            string relPath = ExtractRelativePath(in callbackInfo);
            var opCts = TryCreateLinkedLifetimeCts();
            if (opCts is null)
            {
                SendPlaceholderError(connKey, transferKey, STATUS_UNSUCCESSFUL);
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var listing = await Client.ListDirectoryAsync(relPath, opCts.Token).ConfigureAwait(false);
                    _ = SendPlaceholders(connKey, transferKey, relPath, listing.Entries);
                    populatedDirs[relPath] = 1;
                }
                catch
                {
                    SendPlaceholderError(connKey, transferKey, STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE);
                }
                finally { opCts.Dispose(); }
            });
        }
        catch
        {
            try { SendPlaceholderError(connKey, transferKey, STATUS_UNSUCCESSFUL); } catch { }
        }
    }

    private int SendPlaceholders(long connKey, long transferKey, string parentRelPath, IReadOnlyList<BiRDShareEntry> entries)
    {
        var allocatedPtrs = new List<IntPtr>();
        try
        {
            IntPtr arrayPtr = BuildPlaceholderArray(parentRelPath, entries, allocatedPtrs, out int count);

            var opInfo = new CF_OPERATION_INFO
            {
                StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                Type = CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS,
                ConnectionKey = connKey,
                TransferKey = transferKey
            };
            var opParams = new CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS
            {
                ParamSize = (uint)Marshal.SizeOf<CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS>(),
                Flags = CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION,
                CompletionStatus = STATUS_SUCCESS,
                PlaceholderTotalCount = count,
                PlaceholderArray = arrayPtr,
                PlaceholderCount = (uint)count,
                EntriesProcessed = 0
            };

            return CfExecuteTransferPlaceholders(ref opInfo, ref opParams);
        }
        finally
        {
            foreach (var ptr in allocatedPtrs)
                Marshal.FreeHGlobal(ptr);
        }
    }

    private static void SendPlaceholderError(long connKey, long transferKey, int ntStatus)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS,
            ConnectionKey = connKey,
            TransferKey = transferKey
        };
        var opParams = new CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS
        {
            ParamSize = (uint)Marshal.SizeOf<CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS>(),
            Flags = 0,
            CompletionStatus = ntStatus,
            PlaceholderTotalCount = 0,
            PlaceholderArray = IntPtr.Zero,
            PlaceholderCount = 0,
            EntriesProcessed = 0
        };
        _ = CfExecuteTransferPlaceholders(ref opInfo, ref opParams);
    }

    private void OnFetchData(in CF_CALLBACK_INFO callbackInfo, in CF_CALLBACK_PARAMETERS callbackParameters)
    {
        long connKey = callbackInfo.ConnectionKey;
        long transferKey = callbackInfo.TransferKey;
        long reqOffset = callbackParameters.FetchData.RequiredFileOffset;
        long reqLength = callbackParameters.FetchData.RequiredLength;
        long fileSize = callbackInfo.FileSize;
        try
        {
            string relPath = ExtractRelativePath(in callbackInfo);
            var xferCts = TryCreateLinkedLifetimeCts();
            if (xferCts is null)
            {
                ExecuteTransferData(connKey, transferKey, [], 0, reqOffset, STATUS_UNSUCCESSFUL);
                return;
            }
            activeTransfers[transferKey] = xferCts;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (ReadWrite) recentHydratedPaths[relPath] = DateTimeOffset.UtcNow;
                    long endOffset = Math.Min(fileSize, reqOffset + reqLength);
                    long cursor = reqOffset;
                    byte[] chunk = new byte[HydrationChunkBytes];

                    if (cursor >= endOffset)
                    {
                        ExecuteTransferData(connKey, transferKey, chunk, 0, cursor, STATUS_SUCCESS);
                        return;
                    }

                    while (cursor < endOffset)
                    {
                        xferCts.Token.ThrowIfCancellationRequested();
                        int want = (int)Math.Min(chunk.Length, endOffset - cursor);
                        int got = await Client.ReadRangeAsync(relPath, cursor, chunk, want, xferCts.Token).ConfigureAwait(false);
                        if (got <= 0)
                            throw new EndOfStreamException("Remote file ended unexpectedly.");

                        int hr = ExecuteTransferData(connKey, transferKey, chunk, got, cursor, STATUS_SUCCESS);
                        if (hr < 0) break;
                        cursor += got;
                        if (ReadWrite) recentHydratedPaths[relPath] = DateTimeOffset.UtcNow;
                    }
                }
                catch (OperationCanceledException)
                {
                    ExecuteTransferData(connKey, transferKey, [], 0, reqOffset, STATUS_UNSUCCESSFUL);
                }
                catch
                {
                    ExecuteTransferData(connKey, transferKey, [], 0, reqOffset, STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE);
                }
                finally
                {
                    activeTransfers.TryRemove(transferKey, out _);
                    xferCts.Dispose();
                }
            });
        }
        catch
        {
            try { ExecuteTransferData(connKey, transferKey, [], 0, reqOffset, STATUS_UNSUCCESSFUL); } catch { }
        }
    }

    private void OnCancelFetchData(in CF_CALLBACK_INFO callbackInfo, in CF_CALLBACK_PARAMETERS callbackParameters)
    {
        try
        {
            if (activeTransfers.TryGetValue(callbackInfo.TransferKey, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }
        catch { }
    }

    private static int ExecuteTransferData(long connKey, long transferKey, byte[] data, int length, long offset, int ntStatus)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = connKey,
            TransferKey = transferKey
        };

        GCHandle pinned = default;
        try
        {
            IntPtr bufPtr = IntPtr.Zero;
            if (length > 0)
            {
                pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
                bufPtr = pinned.AddrOfPinnedObject();
            }
            var opParams = new CF_OPERATION_PARAMETERS_TRANSFER_DATA
            {
                ParamSize = (uint)Marshal.SizeOf<CF_OPERATION_PARAMETERS_TRANSFER_DATA>(),
                Flags = 0,
                CompletionStatus = ntStatus,
                Buffer = bufPtr,
                Offset = offset,
                Length = length
            };
            return CfExecuteTransferData(ref opInfo, ref opParams);
        }
        finally
        {
            if (pinned.IsAllocated) pinned.Free();
        }
    }

    private string ExtractRelativePath(in CF_CALLBACK_INFO info)
    {
        if (info.FileIdentity != IntPtr.Zero && info.FileIdentityLength > 0 && info.FileIdentityLength <= 4096)
        {
            byte[] bytes = new byte[info.FileIdentityLength];
            Marshal.Copy(info.FileIdentity, bytes, 0, bytes.Length);
            return BiRDShareClient.NormalizeRelativePath(Encoding.UTF8.GetString(bytes));
        }
        if (info.NormalizedPath != IntPtr.Zero)
        {
            string? norm = Marshal.PtrToStringUni(info.NormalizedPath);
            if (!string.IsNullOrEmpty(norm))
            {
                int idx = norm.IndexOf(Path.GetFileName(LocalSyncRootPath), StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tail = norm[(idx + Path.GetFileName(LocalSyncRootPath).Length)..];
                    return BiRDShareClient.NormalizeRelativePath(tail);
                }
            }
        }
        return "";
    }

    // Write-back sync for read-write shares: local creates/edits/renames/deletes sync back to the host.
    private void StartWriteBackWatcher()
    {
        watcher = new FileSystemWatcher(LocalSyncRootPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        watcher.Created += (_, e) => OnLocalCreatedOrChanged(e.FullPath);
        watcher.Changed += (_, e) => OnLocalCreatedOrChanged(e.FullPath);
        watcher.Renamed += (_, e) => OnLocalRenamed(e.OldFullPath, e.FullPath);
        watcher.Deleted += (_, e) => OnLocalDeleted(e.FullPath);
    }

    private void OnLocalCreatedOrChanged(string fullPath)
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        string rel = ToRelativePath(fullPath);
        if (string.IsNullOrEmpty(rel) || rel.StartsWith(".bird-", StringComparison.OrdinalIgnoreCase)) return;
        if (IsRecentlyHydrated(rel) || IsRecentlyRemoteSynced(rel)) return;
        recentLocalMutations[rel] = DateTimeOffset.UtcNow;

        if (Directory.Exists(fullPath))
        {
            try
            {
                var attrs = File.GetAttributes(fullPath);
                if (((int)attrs & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0) return;
            }
            catch { return; }

            _ = Task.Run(async () =>
            {
                try { await Client.CreateDirectoryAsync(rel, lifetimeCts.Token).ConfigureAwait(false); }
                catch { }
            });
            return;
        }

        ScheduleFileUpload(fullPath, rel);
    }

    private void ScheduleFileUpload(string fullPath, string rel)
    {
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token);
        if (pendingUploads.TryGetValue(rel, out var prev))
        {
            try { prev.Cancel(); } catch { }
        }
        pendingUploads[rel] = nextCts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, nextCts.Token).ConfigureAwait(false);
                if (!File.Exists(fullPath) || IsRecentlyHydrated(rel)) return;
                var attrs = File.GetAttributes(fullPath);
                if (((int)attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0) return;

                // Wait briefly if another process (Explorer/editor) still holds an exclusive write handle.
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    nextCts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        using var probe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        break;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(250, nextCts.Token).ConfigureAwait(false);
                    }
                }
                await Client.UploadFileAsync(fullPath, rel, null, nextCts.Token).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                if (pendingUploads.TryGetValue(rel, out var cur) && ReferenceEquals(cur, nextCts))
                    pendingUploads.TryRemove(rel, out _);
                nextCts.Dispose();
            }
        });
    }

    private void OnLocalRenamed(string oldFullPath, string newFullPath)
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        string oldRel = ToRelativePath(oldFullPath);
        string newRel = ToRelativePath(newFullPath);
        if (string.IsNullOrEmpty(oldRel) || string.IsNullOrEmpty(newRel)) return;
        if (IsRecentlyRemoteSynced(oldRel) || IsRecentlyRemoteSynced(newRel)) return;
        recentLocalMutations[newRel] = DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            try { await Client.MoveAsync(oldRel, newRel, lifetimeCts.Token).ConfigureAwait(false); }
            catch { }
        });
    }

    private void OnLocalDeleted(string fullPath)
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        string rel = ToRelativePath(fullPath);
        if (string.IsNullOrEmpty(rel)) return;
        if (IsRecentlyRemoteSynced(rel)) return;
        _ = Task.Run(async () =>
        {
            try { await Client.DeleteAsync(rel, lifetimeCts.Token).ConfigureAwait(false); }
            catch { }
        });
    }

    // Remote-to-local reconciliation: detects files added, overwritten, or deleted on the host
    // and dehydrates/updates local CfApi placeholders so mapped drives never serve stale cached copies.
    private void StartRemoteSyncLoop()
    {
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(2500));
            try
            {
                while (await timer.WaitForNextTickAsync(lifetimeCts.Token).ConfigureAwait(false))
                {
                    await RefreshNowAsync(lifetimeCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    public async Task RefreshNowAsync(CancellationToken ct = default)
    {
        if (disposed) return;
        if (!await remoteSyncGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            foreach (string relDir in populatedDirs.Keys.ToArray())
            {
                ct.ThrowIfCancellationRequested();
                await ReconcileDirectoryAsync(relDir, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            try { remoteSyncGate.Release(); } catch { }
        }
    }

    private async Task ReconcileDirectoryAsync(string relDir, CancellationToken ct)
    {
        string localDir = string.IsNullOrEmpty(relDir)
            ? LocalSyncRootPath
            : Path.Combine(LocalSyncRootPath, relDir.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(localDir))
        {
            populatedDirs.TryRemove(relDir, out _);
            return;
        }

        BiRDShareListing listing;
        try { listing = await Client.ListDirectoryAsync(relDir, ct).ConfigureAwait(false); }
        catch { return; }

        var remoteByName = new Dictionary<string, BiRDShareEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in listing.Entries)
        {
            if (BiRDShareClient.IsSafeEntryName(entry.Name))
                remoteByName[entry.Name] = entry;
        }

        var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toCreate = new List<BiRDShareEntry>();

        string[] localEntries;
        try { localEntries = Directory.GetFileSystemEntries(localDir); }
        catch { return; }

        foreach (string fullPath in localEntries)
        {
            string name = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(name) || name.StartsWith(".bird-", StringComparison.OrdinalIgnoreCase)) continue;
            localNames.Add(name);
            string childRel = BiRDShareClient.CombineRelativePath(relDir, name);

            if (!remoteByName.TryGetValue(name, out var remote))
            {
                // Entry was deleted remotely; skip if a local edit/create is in flight.
                if (pendingUploads.ContainsKey(childRel) || IsRecentlyMutatedLocally(childRel)) continue;
                MarkRemoteSynced(childRel);
                try
                {
                    if (Directory.Exists(fullPath))
                    {
                        Directory.Delete(fullPath, recursive: true);
                        populatedDirs.TryRemove(childRel, out _);
                    }
                    else if (File.Exists(fullPath))
                    {
                        File.SetAttributes(fullPath, FileAttributes.Normal);
                        File.Delete(fullPath);
                    }
                }
                catch { }
                continue;
            }

            if (remote.IsDirectory) continue;
            if (pendingUploads.ContainsKey(childRel) || IsRecentlyMutatedLocally(childRel)) continue;

            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists) continue;
                bool sizeChanged = info.Length != remote.Size;
                bool mtimeChanged = Math.Abs((remote.ModifiedUtc.UtcDateTime - info.LastWriteTimeUtc).TotalMilliseconds) > 500;
                if (sizeChanged || mtimeChanged)
                {
                    RefreshExistingPlaceholder(localDir, fullPath, childRel, remote);
                }
            }
            catch { }
        }

        foreach (var kv in remoteByName)
        {
            if (!localNames.Contains(kv.Key))
                toCreate.Add(kv.Value);
        }

        if (toCreate.Count > 0)
        {
            foreach (var entry in toCreate)
                MarkRemoteSynced(BiRDShareClient.CombineRelativePath(relDir, entry.Name));

            var allocatedPtrs = new List<IntPtr>();
            try
            {
                IntPtr arrayPtr = BuildPlaceholderArray(relDir, toCreate, allocatedPtrs, out int safeCount);
                if (safeCount > 0)
                    _ = CfCreatePlaceholders(localDir, arrayPtr, (uint)safeCount, 0, out _);
            }
            catch { }
            finally
            {
                foreach (var ptr in allocatedPtrs)
                    Marshal.FreeHGlobal(ptr);
            }
        }
    }

    private void RefreshExistingPlaceholder(string parentLocalDir, string fullPath, string childRel, BiRDShareEntry remote)
    {
        MarkRemoteSynced(childRel);
        byte[] idBytes = Encoding.UTF8.GetBytes(childRel);
        IntPtr idPtr = Marshal.AllocHGlobal(idBytes.Length);
        IntPtr handle = IntPtr.Zero;
        try
        {
            Marshal.Copy(idBytes, 0, idPtr, idBytes.Length);
            long modFileTime = ToSafeFileTime(remote.ModifiedUtc);
            long creFileTime = ToSafeFileTime(remote.CreatedUtc);
            var fsMeta = new CF_FS_METADATA
            {
                BasicInfo = new FILE_BASIC_INFO
                {
                    CreationTime = creFileTime,
                    LastAccessTime = modFileTime,
                    LastWriteTime = modFileTime,
                    ChangeTime = modFileTime,
                    FileAttributes = (uint)(ReadWrite ? FileAttributes.Normal : FileAttributes.ReadOnly)
                },
                FileSize = remote.Size
            };

            int openHr = CfOpenFileWithOplock(fullPath, CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAG_WRITE_ACCESS, out handle);
            if (openHr >= 0 && handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                long usn = 0;
                int updHr = CfUpdatePlaceholder(
                    handle,
                    ref fsMeta,
                    idPtr,
                    (uint)idBytes.Length,
                    IntPtr.Zero,
                    0,
                    CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAG_DEHYDRATE | CF_UPDATE_FLAG_DISABLE_ON_DEMAND_POPULATION,
                    ref usn,
                    IntPtr.Zero);
                CfCloseHandle(handle);
                handle = IntPtr.Zero;
                if (updHr >= 0) return;
            }
            else if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                CfCloseHandle(handle);
                handle = IntPtr.Zero;
            }

            // Fallback (e.g. file was previously converted to a non-placeholder file after local write-back):
            // replace with a fresh dehydrated placeholder pointing to the updated remote file.
            File.SetAttributes(fullPath, FileAttributes.Normal);
            File.Delete(fullPath);
            var allocatedPtrs = new List<IntPtr>();
            try
            {
                IntPtr arrayPtr = BuildPlaceholderArray(
                    BiRDShareClient.NormalizeRelativePath(Path.GetDirectoryName(childRel)?.Replace('\\', '/')),
                    [remote],
                    allocatedPtrs,
                    out int safeCount);
                if (safeCount > 0)
                    _ = CfCreatePlaceholders(parentLocalDir, arrayPtr, (uint)safeCount, 0, out _);
            }
            finally
            {
                foreach (var ptr in allocatedPtrs)
                    Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
        finally
        {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                try { CfCloseHandle(handle); } catch { }
            }
            Marshal.FreeHGlobal(idPtr);
        }
    }

    private void MarkRemoteSynced(string rel) => recentRemoteSyncedPaths[rel] = DateTimeOffset.UtcNow;

    private bool IsRecentlyRemoteSynced(string rel)
    {
        if (!recentRemoteSyncedPaths.TryGetValue(rel, out var ts)) return false;
        if (DateTimeOffset.UtcNow - ts < TimeSpan.FromSeconds(3.0)) return true;
        recentRemoteSyncedPaths.TryRemove(rel, out _);
        return false;
    }

    private bool IsRecentlyMutatedLocally(string rel)
    {
        if (!recentLocalMutations.TryGetValue(rel, out var ts)) return false;
        if (DateTimeOffset.UtcNow - ts < TimeSpan.FromSeconds(4.0)) return true;
        recentLocalMutations.TryRemove(rel, out _);
        return false;
    }

    private bool IsRecentlyHydrated(string rel)
    {
        if (!recentHydratedPaths.TryGetValue(rel, out var ts)) return false;
        if (DateTimeOffset.UtcNow - ts < TimeSpan.FromSeconds(2.5)) return true;
        recentHydratedPaths.TryRemove(rel, out _);
        return false;
    }

    private string ToRelativePath(string fullPath)
    {
        try
        {
            string rel = Path.GetRelativePath(LocalSyncRootPath, fullPath);
            if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal)) return "";
            return BiRDShareClient.NormalizeRelativePath(rel);
        }
        catch { return ""; }
    }

    private static long ToSafeFileTime(DateTimeOffset dto)
    {
        try
        {
            long ft = dto.ToFileTime();
            return ft > 0 ? ft : DateTimeOffset.UtcNow.ToFileTime();
        }
        catch { return DateTimeOffset.UtcNow.ToFileTime(); }
    }

    private static string SanitizeFolderName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(invalid.Contains(c) || c == ' ' ? '_' : c);
        return sb.Length == 0 ? "Share" : sb.ToString();
    }

    public void Dispose()
    {
        lock (lifetimeGate)
        {
            if (disposed) return;
            disposed = true;
            try { lifetimeCts.Cancel(); } catch { }
        }

        if (watcher is not null)
        {
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
            watcher = null;
        }
        foreach (var kv in activeTransfers)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        foreach (var kv in pendingUploads)
        {
            try { kv.Value.Cancel(); } catch { }
        }

        if (driveMapped)
        {
            try { DefineDosDeviceW(DDD_REMOVE_DEFINITION | DDD_EXACT_MATCH_ON_REMOVE, $"{DriveLetter}:", LocalSyncRootPath); } catch { }
            driveMapped = false;
        }
        if (connectionKey != 0)
        {
            try { CfDisconnectSyncRoot(connectionKey); } catch { }
            connectionKey = 0;
        }
        if (syncRootRegistered)
        {
            try { CfUnregisterSyncRoot(LocalSyncRootPath); } catch { }
            syncRootRegistered = false;
        }
        try { if (Directory.Exists(LocalSyncRootPath)) Directory.Delete(LocalSyncRootPath, recursive: true); } catch { }
        if (mountLockStream is not null)
        {
            try { mountLockStream.Dispose(); } catch { }
            mountLockStream = null;
        }
        if (!string.IsNullOrEmpty(mountLockPath))
        {
            try { if (File.Exists(mountLockPath)) File.Delete(mountLockPath); } catch { }
            mountLockPath = null;
        }
        Client.Dispose();
        lock (lifetimeGate) { lifetimeCts.Dispose(); }
        remoteSyncGate.Dispose();
    }

    // --- Native CfApi (cldapi.dll) & DefineDosDevice P/Invoke ---

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CfCallbackDelegate(in CF_CALLBACK_INFO callbackInfo, in CF_CALLBACK_PARAMETERS callbackParameters);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CF_SYNC_REGISTRATION
    {
        public uint StructSize;
        public string ProviderName;
        public string ProviderVersion;
        public IntPtr SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public IntPtr FileIdentity;
        public uint FileIdentityLength;
        public Guid ProviderId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_HYDRATION_POLICY { public ushort Primary; public ushort Modifier; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_POPULATION_POLICY { public ushort Primary; public ushort Modifier; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_SYNC_POLICIES
    {
        public uint StructSize;
        public CF_HYDRATION_POLICY Hydration;
        public CF_POPULATION_POLICY Population;
        public uint InSync;
        public uint HardLink;
        public uint PlaceholderManagement;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_CALLBACK_REGISTRATION
    {
        public uint Type;
        public CfCallbackDelegate? Callback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_CALLBACK_INFO
    {
        public uint StructSize;
        public long ConnectionKey;
        public IntPtr CallbackContext;
        public IntPtr VolumeGuidName;
        public IntPtr VolumeDosName;
        public uint VolumeSerialNumber;
        public long SyncRootFileId;
        public IntPtr SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public long FileId;
        public long FileSize;
        public IntPtr FileIdentity;
        public uint FileIdentityLength;
        public IntPtr NormalizedPath;
        public long TransferKey;
        public byte PriorityHint;
        public IntPtr CorrelationVector;
        public IntPtr ProcessInfo;
        public long RequestKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_CALLBACK_PARAMETERS_FETCH_DATA
    {
        public uint Flags;
        public long RequiredFileOffset;
        public long RequiredLength;
        public long OptionalFileOffset;
        public long OptionalLength;
        public long LastDehydrationTime;
        public uint LastDehydrationReason;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_CALLBACK_PARAMETERS_FETCH_PLACEHOLDERS
    {
        public uint Flags;
        public IntPtr Pattern;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct CF_CALLBACK_PARAMETERS
    {
        [FieldOffset(0)] public uint ParamSize;
        [FieldOffset(8)] public CF_CALLBACK_PARAMETERS_FETCH_DATA FetchData;
        [FieldOffset(8)] public CF_CALLBACK_PARAMETERS_FETCH_PLACEHOLDERS FetchPlaceholders;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_FS_METADATA
    {
        public FILE_BASIC_INFO BasicInfo;
        public long FileSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_PLACEHOLDER_CREATE_INFO
    {
        public IntPtr RelativeFileName;
        public CF_FS_METADATA FsMetadata;
        public IntPtr FileIdentity;
        public uint FileIdentityLength;
        public uint Flags;
        public int Result;
        public long CreateUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CF_OPERATION_INFO
    {
        public uint StructSize;
        public uint Type;
        public long ConnectionKey;
        public long TransferKey;
        public IntPtr CorrelationVector;
        public IntPtr SyncStatus;
        public long RequestKey;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct CF_OPERATION_PARAMETERS_TRANSFER_DATA
    {
        [FieldOffset(0)] public uint ParamSize;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public int CompletionStatus;
        [FieldOffset(16)] public IntPtr Buffer;
        [FieldOffset(24)] public long Offset;
        [FieldOffset(32)] public long Length;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS
    {
        [FieldOffset(0)] public uint ParamSize;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public int CompletionStatus;
        [FieldOffset(16)] public long PlaceholderTotalCount;
        [FieldOffset(24)] public IntPtr PlaceholderArray;
        [FieldOffset(32)] public uint PlaceholderCount;
        [FieldOffset(36)] public uint EntriesProcessed;
    }

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfRegisterSyncRoot(string syncRootPath, ref CF_SYNC_REGISTRATION registration, ref CF_SYNC_POLICIES policies, uint registerFlags);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfUnregisterSyncRoot(string syncRootPath);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfConnectSyncRoot(string syncRootPath, [In] CF_CALLBACK_REGISTRATION[] callbackTable, IntPtr callbackContext, uint connectFlags, out long connectionKey);

    [DllImport("cldapi.dll")]
    private static extern int CfDisconnectSyncRoot(long connectionKey);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfCreatePlaceholders(string baseDirectoryPath, IntPtr placeholderArray, uint placeholderCount, uint createFlags, out uint entriesProcessed);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfOpenFileWithOplock(string filePath, uint flags, out IntPtr protectedHandle);

    [DllImport("cldapi.dll")]
    private static extern void CfCloseHandle(IntPtr fileHandle);

    [DllImport("cldapi.dll")]
    private static extern int CfUpdatePlaceholder(
        IntPtr fileHandle,
        ref CF_FS_METADATA fsMetadata,
        IntPtr fileIdentity,
        uint fileIdentityLength,
        IntPtr dehydrateRangeArray,
        uint dehydrateRangeCount,
        uint updateFlags,
        ref long updateUsn,
        IntPtr overlapped);

    [DllImport("cldapi.dll", EntryPoint = "CfExecute")]
    private static extern int CfExecuteTransferData(ref CF_OPERATION_INFO opInfo, ref CF_OPERATION_PARAMETERS_TRANSFER_DATA opParams);

    [DllImport("cldapi.dll", EntryPoint = "CfExecute")]
    private static extern int CfExecuteTransferPlaceholders(ref CF_OPERATION_INFO opInfo, ref CF_OPERATION_PARAMETERS_TRANSFER_PLACEHOLDERS opParams);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DefineDosDeviceW(uint dwFlags, string lpDeviceName, string lpTargetPath);
}

// Process-wide registry of active BiRD CfApi virtual drive mounts with automatic exit cleanup.
public static class BiRDCloudDriveManager
{
    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, CloudDriveMount> MountsByResource = new();
    private static bool exitHooked;

    public static CloudDriveMount? GetMount(Guid resourceId)
    {
        lock (Gate) return MountsByResource.TryGetValue(resourceId, out var m) ? m : null;
    }

    public static CloudDriveMount MountOrGet(NestResourceDescriptor resource, char? preferredLetter = null)
    {
        if (string.IsNullOrWhiteSpace(resource.AccessUrl))
            throw new InvalidOperationException("Share is not reachable yet (missing host VPN address).");

        lock (Gate)
        {
            if (!exitHooked)
            {
                exitHooked = true;
                CloudDriveMount.CleanupStaleMounts();
                AppDomain.CurrentDomain.ProcessExit += (_, _) => UnmountAll();
                Application.ApplicationExit += (_, _) => UnmountAll();
            }

            if (MountsByResource.TryGetValue(resource.Id, out var existing))
                return existing;

            char letter = preferredLetter ?? CloudDriveMount.GetAvailableDriveLetters().FirstOrDefault();
            if (letter == '\0')
                throw new IOException("No free Windows drive letters (D:-Z:) are available.");

            bool rw = string.Equals(resource.AccessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase);
            var mount = CloudDriveMount.Mount(resource.Id, resource.HostName, resource.Name, resource.AccessUrl, rw, letter);
            MountsByResource[resource.Id] = mount;
            return mount;
        }
    }

    public static bool Unmount(Guid resourceId)
    {
        CloudDriveMount? target = null;
        lock (Gate)
        {
            if (MountsByResource.TryGetValue(resourceId, out target))
                MountsByResource.Remove(resourceId);
        }
        if (target is null) return false;
        target.Dispose();
        return true;
    }

    public static void UnmountAll()
    {
        CloudDriveMount[] all;
        lock (Gate)
        {
            all = MountsByResource.Values.ToArray();
            MountsByResource.Clear();
        }
        foreach (var m in all)
        {
            try { m.Dispose(); } catch { }
        }
    }
}
