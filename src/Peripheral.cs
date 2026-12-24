using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Foundation.Metadata;

namespace PadHop
{
    internal enum LinkState { Starting, NoAdapter, BluetoothOff, NotSupported, Failed, Waiting, Connected }
    internal enum Report { Keyboard = 1, Mouse = 2, Consumer = 3, Absolute = 4 }

    /// <summary>
    /// 이 PC를 블루투스 키보드·마우스로 내보낸다(HID over GATT). 아이패드에는 아무것도 깔지 않는다.
    /// 연결된 기기 하나에만 보낸다. 상태가 바뀌면 Changed를 부르며, 부르는 스레드는 정해져 있지 않다.
    /// </summary>
    internal sealed class Peripheral
    {
        private sealed class Host
        {
            public string Id = "", Name = "";
            public readonly Dictionary<Report, GattSubscribedClient> Clients = new Dictionary<Report, GattSubscribedClient>();
        }

        private static Guid Id16(ushort id) => new Guid($"0000{id:x4}-0000-1000-8000-00805f9b34fb");

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<Report, GattLocalCharacteristic> _inputs = new Dictionary<Report, GattLocalCharacteristic>();
        private readonly Dictionary<string, BluetoothLEDevice> _devices = new Dictionary<string, BluetoothLEDevice>();
        private readonly Dictionary<Report, byte[]> _last = new Dictionary<Report, byte[]>();
        private readonly Timer _watch;
        private GattServiceProvider? _hid, _battery;
        private Radio? _radio;
        private volatile Host? _host;
        private volatile bool _stopped = true;
        private int _failures, _quietTicks;

        /// <summary>시험용. 블루투스 없이 연결된 것처럼 굴고 보낸 내용을 파일에 적는다.</summary>
        private readonly string? _trace = Environment.GetEnvironmentVariable("PADHOP_TRACE");

        public LinkState State { get; private set; } = LinkState.Starting;
        public string Detail { get; private set; } = "";
        public bool Basic { get; private set; }
        public bool Ready => _host != null;
        public string HostName => _host?.Name ?? "";
        public string HostId => _host?.Id ?? "";
        /// <summary>여러 기기가 붙어 있으면 이 기기를 고른다.</summary>
        public string PreferredId = "";
        /// <summary>아이패드와 협상된 전송 간격(ms). 모르면 0.</summary>
        public volatile int IntervalMs;
        public event Action? Changed;

        public Peripheral() => _watch = new Timer(_ => Watch(), null, Timeout.Infinite, Timeout.Infinite);

        /// <summary>윈도우 블루투스가 바쁘면 부르는 것만으로 몇 초씩 막힌다. 그래서 늘 다른 스레드에서 한다.</summary>
        public Task StartAsync(bool basic) => Task.Run(() => StartCoreAsync(basic));

        private async Task StartCoreAsync(bool basic)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _stopped = false;
                Basic = basic;
                if (_trace != null) { _host = new Host { Id = "test", Name = "iPad(시험)" }; Set(LinkState.Connected); return; }
                await PublishAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Unpublish();
                Set(LinkState.Failed, $"{ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            }
            finally
            {
                _gate.Release();
                _watch.Change(3000, 3000);
            }
        }

        public void Stop()
        {
            _stopped = true;
            _watch.Change(Timeout.Infinite, Timeout.Infinite);
            Unpublish();
        }

        private void Set(LinkState state, string detail = "")
        {
            if (State == state && Detail == detail) return;
            State = state;
            Detail = detail;
            Log.Write($"[상태] {state} {detail}");
            Changed?.Invoke();
        }

        private async Task PublishAsync()
        {
            Unpublish();
            Set(LinkState.Starting);

            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null) { Set(LinkState.NoAdapter); return; }
            if (_radio == null)
            {
                _radio = await adapter.GetRadioAsync();
                if (_radio != null) _radio.StateChanged += (r, _) =>
                {
                    Log.Write($"[블루투스] {r.State}");
                    if (_stopped) return;
                    if (r.State != RadioState.On) { _host = null; Set(LinkState.BluetoothOff); return; }
                    if (_hid == null) { _failures = 0; _ = StartAsync(Basic); return; }
                    Set(LinkState.Waiting);
                    Recheck();
                };
            }
            if (_radio != null && _radio.State != RadioState.On) { Set(LinkState.BluetoothOff); return; }
            Log.Write($"[어댑터] LE={adapter.IsLowEnergySupported} 주변기기={adapter.IsPeripheralRoleSupported} 보안연결={adapter.AreLowEnergySecureConnectionsSupported}");
            if (!adapter.IsLowEnergySupported || !adapter.IsPeripheralRoleSupported) { Set(LinkState.NotSupported); return; }

            var made = await GattServiceProvider.CreateAsync(Id16(0x1812));
            if (made.Error != BluetoothError.Success) { Set(LinkState.Failed, "0x1812 " + made.Error); return; }
            _hid = made.ServiceProvider;
            var service = _hid.Service;

            await AddStatic(service, 0x2A4A, new byte[] { 0x11, 0x01, 0x00, 0x03 });
            await AddStatic(service, 0x2A4B, HidMap.Build(Basic));
            await AddProtocolMode(service);
            await AddSink(service, 0x2A4C); // HID Control Point

            await AddInput(service, Report.Keyboard, 8);
            await AddLeds(service);
            if (Basic) await AddInput(service, Report.Mouse, 6);
            else
            {
                await AddInput(service, Report.Absolute, 5);
                await AddInput(service, Report.Mouse, 4);
                await AddInput(service, Report.Consumer, 2);
            }

            var battery = await GattServiceProvider.CreateAsync(Id16(0x180F));
            if (battery.Error == BluetoothError.Success)
            {
                _battery = battery.ServiceProvider;
                var level = await _battery.Service.CreateCharacteristicAsync(Id16(0x2A19), new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
                    ReadProtectionLevel = GattProtectionLevel.Plain
                });
                if (level.Error == BluetoothError.Success)
                    level.Characteristic.ReadRequested += (_, a) => Answer(a, () => new byte[] { 100 });
            }

            _hid.AdvertisementStatusChanged += (_, a) => Log.Write($"[알림] {a.Status} {a.Error}");
            _hid.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });

            // 켜지는 도중에는 Aborted가 잠깐 보인다. 실제로 켜질 때까지 기다린다.
            for (int i = 0; i < 100 && _hid.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Started; i++)
                await Task.Delay(100).ConfigureAwait(false);
            if (_hid.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Started)
            {
                Set(LinkState.Failed, "advertising " + _hid.AdvertisementStatus);
                return;
            }
            _failures = 0;
            Log.Write($"[준비] {(Basic ? "예비 구성" : "기본 구성")}으로 아이패드를 기다립니다");
            PickHost();
        }

        private void Unpublish()
        {
            _host = null;
            IntervalMs = 0;
            foreach (var c in _inputs.Values) c.SubscribedClientsChanged -= OnSubscribers;
            lock (_inputs) _inputs.Clear();
            try { if (_hid?.AdvertisementStatus == GattServiceProviderAdvertisementStatus.Started) _hid.StopAdvertising(); } catch { }
            _hid = _battery = null;
            lock (_devices)
            {
                foreach (var d in _devices.Values) { d.ConnectionStatusChanged -= OnConnection; d.Dispose(); }
                _devices.Clear();
            }
        }

        // ------------------------------------------------------------------ GATT 항목

        private static void Check(BluetoothError error, string what)
        {
            if (error != BluetoothError.Success) throw new InvalidOperationException($"{what}: {error}");
        }

        /// <summary>고정 값은 윈도우가 직접 답한다. 긴 값을 나눠 읽는 것까지 처리해 준다.</summary>
        private static async Task AddStatic(GattLocalService service, ushort id, byte[] value)
        {
            var r = await service.CreateCharacteristicAsync(Id16(id), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
                StaticValue = value.AsBuffer()
            });
            Check(r.Error, $"0x{id:X4}");
        }

        private static async Task AddProtocolMode(GattLocalService service)
        {
            var r = await service.CreateCharacteristicAsync(Id16(0x2A4E), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.WriteWithoutResponse,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
                WriteProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            Check(r.Error, "0x2A4E");
            r.Characteristic.ReadRequested += (_, a) => Answer(a, () => new byte[] { 1 });
            r.Characteristic.WriteRequested += (_, a) => Accept(a, null);
        }

        private static async Task AddSink(GattLocalService service, ushort id)
        {
            var r = await service.CreateCharacteristicAsync(Id16(id), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            Check(r.Error, $"0x{id:X4}");
            r.Characteristic.WriteRequested += (_, a) => Accept(a, null);
        }

        private static async Task AddReference(GattLocalCharacteristic c, byte id, byte type)
        {
            var r = await c.CreateDescriptorAsync(Id16(0x2908), new GattLocalDescriptorParameters
            {
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
                StaticValue = new[] { id, type }.AsBuffer()
            });
            Check(r.Error, "0x2908");
        }

        private async Task AddInput(GattLocalService service, Report report, int length)
        {
            var r = await service.CreateCharacteristicAsync(Id16(0x2A4D), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            Check(r.Error, "보고서 " + report);
            lock (_last) _last[report] = new byte[length];
            r.Characteristic.ReadRequested += (_, a) => Answer(a, () => { lock (_last) return _last[report]; });
            await AddReference(r.Characteristic, (byte)report, 1);
            lock (_inputs) _inputs[report] = r.Characteristic;
            r.Characteristic.SubscribedClientsChanged += OnSubscribers;
        }

        private static async Task AddLeds(GattLocalService service)
        {
            var r = await service.CreateCharacteristicAsync(Id16(0x2A4D), new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
                WriteProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            Check(r.Error, "보고서 LED");
            byte leds = 0;
            r.Characteristic.ReadRequested += (_, a) => Answer(a, () => new[] { leds });
            r.Characteristic.WriteRequested += (_, a) => Accept(a, v => { if (v.Length > 0) leds = v[0]; });
            await AddReference(r.Characteristic, (byte)Report.Keyboard, 2);
        }

        private static async void Answer(GattReadRequestedEventArgs args, Func<byte[]> value)
        {
            var deferral = args.GetDeferral();
            try { (await args.GetRequestAsync())?.RespondWithValue(value().AsBuffer()); }
            catch (Exception ex) { Log.Write("[읽기] " + ex.Message); }
            finally { deferral.Complete(); }
        }

        private static async void Accept(GattWriteRequestedEventArgs args, Action<byte[]>? use)
        {
            var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request == null) return;
                use?.Invoke(request.Value.ToArray());
                if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
            }
            catch (Exception ex) { Log.Write("[쓰기] " + ex.Message); }
            finally { deferral.Complete(); }
        }

        // ------------------------------------------------------------------ 연결된 기기

        private void OnSubscribers(GattLocalCharacteristic sender, object args) => PickHost();
        private void OnConnection(BluetoothLEDevice sender, object args)
        {
            Log.Write($"[연결] {sender.Name} {sender.ConnectionStatus}");
            PickHost();
        }

        private readonly SemaphoreSlim _picking = new SemaphoreSlim(1, 1);

        /// <summary>키보드와 마우스를 모두 받겠다고 한 기기 중 하나를 고른다.</summary>
        private async void PickHost()
        {
            await _picking.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_stopped || _hid == null) return;
                var hosts = new Dictionary<string, Host>();
                KeyValuePair<Report, GattLocalCharacteristic>[] inputs;
                lock (_inputs) inputs = _inputs.ToArray();
                foreach (var pair in inputs)
                    foreach (var client in pair.Value.SubscribedClients)
                    {
                        string id = client.Session.DeviceId.Id;
                        if (!hosts.TryGetValue(id, out var h)) hosts[id] = h = new Host { Id = id };
                        h.Clients[pair.Key] = client;
                    }

                var ready = new List<Host>();
                foreach (var h in hosts.Values)
                {
                    BluetoothLEDevice? device;
                    lock (_devices) _devices.TryGetValue(h.Id, out device);
                    if (device == null)
                    {
                        device = await BluetoothLEDevice.FromIdAsync(h.Id);
                        if (device != null)
                        {
                            lock (_devices) _devices[h.Id] = device;
                            device.ConnectionStatusChanged += OnConnection;
                            WatchInterval(device);
                        }
                    }
                    // 짝지은 기기는 연결이 끊겨도 목록에 남으므로 실제 연결 상태를 함께 본다.
                    if (device != null && device.ConnectionStatus != BluetoothConnectionStatus.Connected) continue;
                    h.Name = string.IsNullOrWhiteSpace(device?.Name) || device!.Name.StartsWith("Bluetooth ") ? "아이패드" : device.Name; // 이름을 아직 못 받으면 주소가 온다
                    if (h.Clients.ContainsKey(Report.Keyboard) && h.Clients.ContainsKey(Report.Mouse)) ready.Add(h);
                }

                var pick = ready.FirstOrDefault(h => h.Id == PreferredId) ?? ready.FirstOrDefault(h => h.Id == _host?.Id) ?? ready.LastOrDefault();
                bool changed = pick?.Id != _host?.Id;
                _host = pick;
                if (pick != null)
                {
                    lock (_devices) if (_devices.TryGetValue(pick.Id, out var d)) { ReadInterval(d); if (changed) { _asked = 0; AskFast(d); } }
                    if (changed) Log.Write($"[연결] {pick.Name} 준비됨: {string.Join(", ", pick.Clients.Keys)} / 간격 {IntervalMs}ms");
                }
                Set(pick != null ? LinkState.Connected : LinkState.Waiting, pick?.Name ?? "");
            }
            catch (Exception ex) { Log.Write("[연결] " + ex.Message); }
            finally { _picking.Release(); }
        }

        // 전송 간격은 윈도우 11부터 읽을 수 있다. 윈도우 10에서 아래 두 함수의 본문이 실행되지 않게 따로 둔다.
        private static readonly bool HasInterval = ApiInformation.IsMethodPresent("Windows.Devices.Bluetooth.BluetoothLEDevice", "GetConnectionParameters");
        private void WatchInterval(BluetoothLEDevice d) { if (HasInterval) WatchInterval11(d); }
        private void ReadInterval(BluetoothLEDevice d) { if (HasInterval) ReadInterval11(d); }
        private void AskFast(BluetoothLEDevice d) { if (HasInterval) AskFast11(d); }

        private IDisposable? _fast; // 놓으면 요청이 풀린다

        /// <summary>기기가 정한 간격이 길면(갤럭시 탭은 30ms) 커서가 둔하다. 짧은 간격을 부탁한다. 거절해도 그대로 쓸 수 있다.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void AskFast11(BluetoothLEDevice d)
        {
            _fast?.Dispose();
            var r = d.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
            _fast = r;
            Log.Write("[연결] 빠른 간격 요청 " + r.Status);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WatchInterval11(BluetoothLEDevice d) => d.ConnectionParametersChanged += (s, _) => { if (s.DeviceId == _host?.Id) ReadInterval11(s); };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReadInterval11(BluetoothLEDevice d)
        {
            int ms = (int)Math.Ceiling(d.GetConnectionParameters().ConnectionInterval * 1.25);
            if (ms == IntervalMs) return;
            IntervalMs = ms;
            Log.Write($"[연결] 전송 간격 {ms}ms");
        }

        /// <summary>절전에서 깨거나 드라이버가 되살아난 뒤 알림이 멈춰 있으면 다시 켠다. 계속 실패하면 천천히 한다.</summary>
        private void Watch()
        {
            if (_stopped || _trace != null || _gate.CurrentCount == 0) return;
            bool ok = _hid?.AdvertisementStatus == GattServiceProviderAdvertisementStatus.Started;
            if (Ready) { _recheckAt = 0; AskAgain(); }
            else if (_recheckAt != 0 && Environment.TickCount - _recheckAt > 0) { _recheckAt = 0; ok = false; _quietTicks = 99; }
            if (ok || Ready || State == LinkState.BluetoothOff) { _quietTicks = 0; return; }
            if (++_quietTicks < Math.Min(20, 2 + _failures * 2)) return;
            _quietTicks = 0;
            _failures++;
            Log.Write($"[복구] 다시 켭니다({_failures})");
            _ = StartAsync(Basic);
        }

        /// <summary>윈도우 쪽 짝짓기 기록을 지운다. 구성을 바꾸면 아이패드가 옛 구성을 기억하고 있어 다시 짝지어야 한다.</summary>
        public Task ForgetAsync() => Task.Run(ForgetCoreAsync);

        private async Task ForgetCoreAsync()
        {
            string id = _host?.Id ?? PreferredId;
            if (id == "" || _trace != null) return;
            try
            {
                using (var device = await BluetoothLEDevice.FromIdAsync(id))
                    if (device != null) Log.Write("[연결] 짝짓기 지움 " + (await device.DeviceInformation.Pairing.UnpairAsync()).Status);
            }
            catch (Exception ex) { Log.Write("[연결] 짝짓기 지우기 실패 " + ex.Message); }
        }

        private int _recheckAt, _asked;

        /// <summary>짝지은 직후에는 요청이 묻힐 때가 있어 세 번까지 다시 부탁한다.</summary>
        private void AskAgain()
        {
            var host = _host;
            if (host == null || IntervalMs <= 15 || _asked >= 3) return;
            _asked++;
            BluetoothLEDevice? d;
            lock (_devices) _devices.TryGetValue(host.Id, out d);
            try { if (d != null) AskFast(d); } catch (Exception ex) { Log.Write("[연결] 빠른 간격 요청 실패 " + ex.Message); }
        }

        /// <summary>
        /// 절전에서 깨거나 블루투스를 다시 켰을 때. 서비스를 새로 만들면 짝지은 기기가 자동으로 못 붙는 일이 있어
        /// (안드로이드에서 확인) 그대로 두고 기다린다. 25초 안에 안 붙을 때만 새로 만든다.
        /// </summary>
        public void Recheck()
        {
            _failures = 0;
            _recheckAt = (Environment.TickCount + 25000) | 1;
        }

        /// <summary>보내기 스레드에서만 부른다. 최대 1초 기다린다.</summary>
        public bool Send(Report report, byte[] data)
        {
            if (_trace != null)
            {
                File.AppendAllText(_trace, $"{Environment.TickCount} {report} {BitConverter.ToString(data)}\n");
                return true;
            }
            var host = _host;
            if (host == null || !host.Clients.TryGetValue(report, out var client)) return false;
            GattLocalCharacteristic? c;
            lock (_inputs) if (!_inputs.TryGetValue(report, out c)) return false;
            lock (_last) _last[report] = data;
            try
            {
                var task = c.NotifyValueAsync(data.AsBuffer(), client).AsTask();
                if (!task.Wait(1000)) { Log.Write($"[보내기] {report} 1초 넘게 막힘"); return false; }
                if (task.Result.Status == GattCommunicationStatus.Success) return true;
                Log.Write($"[보내기] {report} {task.Result.Status} {task.Result.ProtocolError}");
            }
            catch (Exception ex) { Log.Write($"[보내기] {report} {ex.GetBaseException().Message}"); }
            return false;
        }
    }
}
