using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace BTAudioSink.Services;

/// <summary>
/// 通用 Windows 播放输出端点（USB、蓝牙、板载扬声器、HDMI/DP 等）的枚举、选择校验与热插拔监听。
///
/// 与 <see cref="BluetoothOutputService"/> 的职责分开：后者只管理「本机去连接蓝牙耳机」，
/// 本类只负责「系统声音最终从哪个渲染端点出来」。只处理 DEVICE_STATE_ACTIVE 的渲染端点，
/// 被禁用、已拔出的端点不会进入可选列表；当前选中值以 GetDefaultAudioEndpoint 回读为准。
/// </summary>
public sealed class RenderOutputService : IDisposable
{
    public sealed record RenderOutputDevice(string EndpointId, string Name, string TypeKey, bool IsCurrent);

    public sealed record SwitchResult(bool Success, string EffectiveEndpointId, string Error);

    private const int DeviceStateActive = 0x00000001;
    private const int ERender = 0;
    private const int ClsCtxAll = 23;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    private static readonly PropertyKey PkeyContainerId = new()
    {
        FormatId = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
        Pid = 2,
    };

    private static readonly PropertyKey PkeyDeviceDesc = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 0,
    };

    private static readonly PropertyKey PkeyFriendlyName = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 14,
    };

    private static readonly PropertyKey PkeyInterfaceFriendlyName = new()
    {
        FormatId = new Guid("026E516E-B814-414B-83CD-856D6FEF4822"),
        Pid = 2,
    };

    private static readonly PropertyKey PkeyFormFactor = new()
    {
        FormatId = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"),
        Pid = 0,
    };

    // PKEY_PnpInterface：形如 "{1}.USB\VID_2717..." 或 "{1}.BTHENUM\..."，是区分 USB/蓝牙/板载最准的字段。
    private static readonly PropertyKey PkeyPnpInterface = new()
    {
        FormatId = new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"),
        Pid = 2,
    };

    // DEVPKEY_Device_EnumeratorName：总线枚举器名，USB 设备为 "USB"，板载常为 "INTELAUDIO"/"HDAUDIO"。
    private static readonly PropertyKey PkeyEnumeratorName = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 24,
    };

    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private IMMDeviceEnumerator? _monitorEnumerator;
    private EndpointNotificationClient? _notificationClient;
    private bool _monitoring;
    private bool _disposed;

    /// <summary>端点插拔、状态、名称或系统默认输出发生变化。回调在 COM 工作线程触发。</summary>
    public event Action? EndpointsChanged;

    public async Task<IReadOnlyList<RenderOutputDevice>> EnumerateActiveAsync()
    {
        HashSet<string> bluetoothContainers;
        try
        {
            bluetoothContainers = await BluetoothOutputService.GetBluetoothContainerIdsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Write(Loc.LogFormat("Log.PlaybackBtIndexFailed", ex.Message));
            bluetoothContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return await Task.Run(() => EnumerateActiveCore(bluetoothContainers)).ConfigureAwait(false);
    }

    /// <summary>枚举当前所有 Active 渲染端点。可在后台线程调用。</summary>
    private static List<RenderOutputDevice> EnumerateActiveCore(HashSet<string> bluetoothContainers)
    {
        var list = new List<RenderOutputDevice>();
        GetDefaultRenderEndpointIds(out string consoleDefault, out _);

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.EnumAudioEndpoints((EDataFlow)ERender, DeviceStateActive, out var collection) < 0
                || collection is null)
                return list;

            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) < 0 || device is null) continue;
                try
                {
                    device.GetState(out uint state);
                    if (state != DeviceStateActive) continue;
                    if (device.GetId(out string endpointId) < 0 || string.IsNullOrWhiteSpace(endpointId)) continue;

                    if (device.OpenPropertyStore(0, out var props) < 0 || props is null) continue;
                    string friendly, interfaceName, deviceDesc, pnpInterface, enumeratorName, typeKey, name;
                    string? containerId;
                    int formFactor;
                    try
                    {
                        friendly = ReadString(props, PkeyFriendlyName) ?? string.Empty;
                        interfaceName = ReadString(props, PkeyInterfaceFriendlyName) ?? string.Empty;
                        deviceDesc = ReadString(props, PkeyDeviceDesc) ?? string.Empty;
                        pnpInterface = ReadString(props, PkeyPnpInterface) ?? string.Empty;
                        enumeratorName = ReadString(props, PkeyEnumeratorName) ?? string.Empty;
                        containerId = ReadGuid(props, PkeyContainerId)?.ToString("D");
                        formFactor = ReadInt32(props, PkeyFormFactor) ?? -1;
                    }
                    finally { Release(props); }

                    var topology = ReadTopologyInfo(device);
                    if (!string.IsNullOrEmpty(pnpInterface)) topology.DeviceIds.Add(pnpInterface);

                    bool isBluetooth = (!string.IsNullOrEmpty(containerId) && bluetoothContainers.Contains(containerId))
                                       || enumeratorName.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
                                       || IsBluetoothTopology(topology.DeviceIds);

                    typeKey = ClassifyType(isBluetooth, friendly, interfaceName, deviceDesc, enumeratorName,
                        topology.DeviceIds, formFactor);

                    name = FirstNonEmpty(friendly, interfaceName, deviceDesc)
                           ?? Loc.Get("Output.UnknownPlaybackName");
                    list.Add(new RenderOutputDevice(endpointId, name, typeKey, endpointId == consoleDefault));
                }
                catch (Exception ex)
                {
                    // 单个端点刚好拔出或属性损坏时跳过它，不能让整块列表变空。
                    AppLog.Write(Loc.LogFormat("Log.PlaybackEndpointSkip", ex.Message));
                }
                finally { Release(device); }
            }

            // 稳定按名称排序，切换选中后卡片不会乱跳到别的位置。
            return list.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Write(Loc.LogFormat("Log.PlaybackEnumFailed", ex.Message));
            return new List<RenderOutputDevice>();
        }
        finally { Release(enumerator); }
    }

    /// <summary>查询指定角色的系统默认渲染端点 ID；取不到返回空字符串。</summary>
    public static string GetDefaultRenderEndpointIdForRole(int role)
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            return ReadDefaultId(enumerator, role);
        }
        catch
        {
            return string.Empty;
        }
        finally { Release(enumerator); }
    }

    /// <summary>一次读取控制台默认（eConsole=0）与媒体默认（eMultimedia=1）渲染端点。</summary>
    public static void GetDefaultRenderEndpointIds(out string consoleEndpointId, out string multimediaEndpointId)
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            consoleEndpointId = ReadDefaultId(enumerator, 0);
            multimediaEndpointId = ReadDefaultId(enumerator, 1);
        }
        catch
        {
            consoleEndpointId = string.Empty;
            multimediaEndpointId = string.Empty;
        }
        finally { Release(enumerator); }
    }

    /// <summary>切换系统播放输出并回读确认 eConsole / eMultimedia 都已指向目标端点。</summary>
    public async Task<SwitchResult> SwitchAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return new SwitchResult(false, string.Empty, "Empty endpoint id");

        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SwitchCoreAsync(endpointId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private static async Task<SwitchResult> SwitchCoreAsync(string endpointId, CancellationToken token)
    {
        if (!IsActiveEndpoint(endpointId))
        {
            GetDefaultRenderEndpointIds(out string c0, out string m0);
            return new SwitchResult(false, FirstNonEmpty(c0, m0) ?? string.Empty, "Endpoint is not active");
        }

        AudioEndpointPolicy.SetDefaultPlaybackEndpoint(endpointId, out string policyError);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            GetDefaultRenderEndpointIds(out string consoleId, out string multimediaId);
            if (string.Equals(consoleId, endpointId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(multimediaId, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                return new SwitchResult(true, endpointId, string.Empty);
            }
            await Task.Delay(150, token).ConfigureAwait(false);
        }

        GetDefaultRenderEndpointIds(out string currentConsole, out string currentMultimedia);
        string effective = FirstNonEmpty(currentConsole, currentMultimedia) ?? string.Empty;
        string detail = string.IsNullOrEmpty(policyError) ? "Default endpoint did not change in time" : policyError;
        return new SwitchResult(false, effective, detail);
    }

    public void StartMonitoring()
    {
        if (_monitoring || _disposed) return;

        try
        {
            _monitorEnumerator = CreateEnumerator();
            _notificationClient = new EndpointNotificationClient(RaiseEndpointsChanged);
            int hr = _monitorEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
            if (hr < 0)
            {
                Release(_monitorEnumerator);
                _monitorEnumerator = null;
                _notificationClient = null;
                AppLog.Write(Loc.LogFormat("Log.PlaybackMonitorFailed", $"0x{hr:X8}"));
                return;
            }

            _monitoring = true;
        }
        catch (Exception ex)
        {
            AppLog.Write(Loc.LogFormat("Log.PlaybackMonitorFailed", ex.Message));
        }
    }

    private void RaiseEndpointsChanged()
    {
        if (_disposed) return;
        try { EndpointsChanged?.Invoke(); }
        catch { /* 订阅方异常不能反抛进 COM 回调线程 */ }
    }

    private static bool IsActiveEndpoint(string endpointId)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.GetDevice(endpointId, out device) < 0 || device is null) return false;
            return device.GetState(out uint state) >= 0 && state == DeviceStateActive;
        }
        catch { return false; }
        finally { Release(device); Release(enumerator); }
    }

    private static string ReadDefaultId(IMMDeviceEnumerator enumerator, int role)
    {
        if (enumerator.GetDefaultAudioEndpoint((EDataFlow)ERender, role, out var device) < 0 || device is null)
            return string.Empty;
        try
        {
            return device.GetId(out string id) >= 0 ? id ?? string.Empty : string.Empty;
        }
        finally { Release(device); }
    }

    private sealed class TopologyInfo
    {
        public readonly List<string> DeviceIds = new();
    }

    private static TopologyInfo ReadTopologyInfo(IMMDevice device)
    {
        var info = new TopologyInfo();

        Guid topologyIid = typeof(IDeviceTopology).GUID;
        if (device.Activate(in topologyIid, ClsCtxAll, IntPtr.Zero, out object? topologyObj) < 0
            || topologyObj is not IDeviceTopology topology)
        {
            if (topologyObj is not null) Release(topologyObj);
            return info;
        }

        try
        {
            if (topology.GetDeviceId(out string ownId) >= 0 && !string.IsNullOrWhiteSpace(ownId))
                info.DeviceIds.Add(ownId);

            // 向驱动侧看一跳，拿声卡/蓝牙音频过滤器的 PNP 实例 ID 辅助判断 USB / BTH。
            if (topology.GetConnectorCount(out uint count) < 0) return info;
            for (uint i = 0; i < count; i++)
            {
                if (topology.GetConnector(i, out var connector) < 0 || connector is null) continue;
                try
                {
                    if (connector.GetConnectedTo(out var other) < 0 || other is null) continue;
                    try
                    {
                        if (other is not IPart part) continue;
                        if (part.GetTopologyObject(out var otherTopology) < 0 || otherTopology is null) continue;
                        try
                        {
                            if (otherTopology.GetDeviceId(out string otherId) >= 0 && !string.IsNullOrWhiteSpace(otherId))
                                info.DeviceIds.Add(otherId);
                        }
                        finally { Release(otherTopology); }
                    }
                    finally { Release(other); }
                }
                finally { Release(connector); }
            }
        }
        catch { /* 拓扑信息只是分类辅助，失败时用属性继续分类 */ }
        finally { Release(topology); }

        return info;
    }

    private static bool IsBluetoothTopology(IEnumerable<string> deviceIds) => deviceIds.Any(id =>
        id.Contains(@"\bth", StringComparison.OrdinalIgnoreCase)
        || id.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase)
        || id.Contains("bthenum", StringComparison.OrdinalIgnoreCase));

    private static string ClassifyType(bool isBluetooth, string friendly, string interfaceName,
        string deviceDesc, string enumeratorName, List<string> ids, int formFactor)
    {
        string upperIds = string.Join(" ", ids).ToUpperInvariant();
        string text = $"{friendly} {interfaceName} {deviceDesc}".ToLowerInvariant();

        // 先判蓝牙：蓝牙适配器本身挂在 USB 上，不能把蓝牙耳机/音箱误判成 USB。
        if (isBluetooth || IsBluetoothTopology(ids)) return "OutputType.Bluetooth";

        // PKEY_PnpInterface 形如 {1}.USB\VID_...；拓扑对侧 PNP ID 形如 {2}.\\?\usb#vid_...。
        if (enumeratorName.Equals("USB", StringComparison.OrdinalIgnoreCase)
            || upperIds.Contains(@"USB\VID_") || upperIds.Contains(@"USB\CLASS_")
            || upperIds.Contains("USB#VID_") || text.Contains("usb"))
            return "OutputType.USB";

        // EndpointFormFactor：SPDIF=8，DigitalAudioDisplayDevice=9（HDMI / DP）。
        if (formFactor == 9
            || text.Contains("hdmi") || text.Contains("displayport")
            || text.Contains("display audio") || text.Contains("displayaudio")
            || text.Contains("nvidia high definition") || text.Contains("amd high definition"))
            return "OutputType.Hdmi";

        if (formFactor == 8 || text.Contains("s/pdif") || text.Contains("spdif"))
            return "OutputType.Spdif";

        if (formFactor is 3 or 5 or 6) return "OutputType.Headphones";
        if (formFactor is 1 or 2 or 7) return "OutputType.Speakers";
        return "OutputType.Audio";
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static IMMDeviceEnumerator CreateEnumerator()
    {
        var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator, throwOnError: true)!;
        return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
    }

    private static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        var variant = new PropVariant();
        try
        {
            if (store.GetValue(ref key, ref variant) < 0) return null;
            if (variant.VarType != 0x001F) return null; // VT_LPWSTR
            return Marshal.PtrToStringUni(variant.PointerValue);
        }
        finally { PropVariantClear(ref variant); }
    }

    private static int? ReadInt32(IPropertyStore store, PropertyKey key)
    {
        var variant = new PropVariant();
        try
        {
            if (store.GetValue(ref key, ref variant) < 0) return null;
            if (variant.VarType is 0x0003 or 0x0013) return variant.IntValue; // VT_I4 / VT_UI4
            return null;
        }
        finally { PropVariantClear(ref variant); }
    }

    private static Guid? ReadGuid(IPropertyStore store, PropertyKey key)
    {
        var variant = new PropVariant();
        try
        {
            if (store.GetValue(ref key, ref variant) < 0) return null;
            if (variant.VarType != 0x0048 || variant.PointerValue == IntPtr.Zero) return null; // VT_CLSID
            return Marshal.PtrToStructure<Guid>(variant.PointerValue);
        }
        finally { PropVariantClear(ref variant); }
    }

    private static void Release(object? comObject)
    {
        try
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
                Marshal.ReleaseComObject(comObject);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_monitoring && _monitorEnumerator is not null && _notificationClient is not null)
        {
            try { _monitorEnumerator.UnregisterEndpointNotificationCallback(_notificationClient); }
            catch { }
        }
        Release(_monitorEnumerator);
        _monitorEnumerator = null;
        _notificationClient = null;
        _monitoring = false;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int Pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public int IntValue;
        [FieldOffset(8)] public IntPtr PointerValue;
    }

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }

    // 不带 ComImport：这个接口由托管回调类实现，由 Windows 反向调用。
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
        void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        void OnDefaultDeviceChanged(EDataFlow dataFlow, int role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
        void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointNotificationClient : IMMNotificationClient
    {
        private readonly Action _changed;
        public EndpointNotificationClient(Action changed) => _changed = changed;

        public void OnDeviceStateChanged(string deviceId, uint newState) => _changed();
        public void OnDeviceAdded(string deviceId) => _changed();
        public void OnDeviceRemoved(string deviceId) => _changed();

        public void OnDefaultDeviceChanged(EDataFlow dataFlow, int role, string defaultDeviceId)
        {
            if ((int)dataFlow == ERender) _changed();
        }

        public void OnPropertyValueChanged(string deviceId, PropertyKey key) => _changed();
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector? connector);
        [PreserveSig] int GetSubunitCount(out uint count);
        [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
        [PreserveSig] int GetPartById(uint id, out IPart? part);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string deviceId);
        [PreserveSig] int GetSignalPath(IPart input, IPart output, bool rejectMixed, out IntPtr signalPath);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig] int GetType(out int connectorType);
        [PreserveSig] int GetDataFlow(out int dataFlow);
        [PreserveSig] int ConnectTo(IConnector? connectTo);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out bool isConnected);
        [PreserveSig] int GetConnectedTo(out IConnector? connectedTo);
        [PreserveSig] int GetConnectorId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPart
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetLocalId(out uint id);
        [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetPartType(out int partType);
        [PreserveSig] int GetSubType(out Guid subType);
        [PreserveSig] int GetControlInterfaceCount(out uint count);
        [PreserveSig] int GetControlInterface(uint index, out IntPtr controlInterface);
        [PreserveSig] int EnumPartsIncoming(out IntPtr parts);
        [PreserveSig] int EnumPartsOutgoing(out IntPtr parts);
        [PreserveSig] int GetTopologyObject(out IDeviceTopology? topology);
        [PreserveSig] int Activate(int clsCtx, in Guid iid, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int RegisterSubtype(in Guid subType, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int UnregisterSubtype(in Guid subType, [MarshalAs(UnmanagedType.LPWStr)] string name);
    }
}
