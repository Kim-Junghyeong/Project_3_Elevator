using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using XGCommLib;

namespace WpfAppXGCommLib
{
    public partial class MainWindow : Window
    {
        private readonly CommObjectFactory20 _factory = new CommObjectFactory20();

        private bool _connected = false;
        private string _endpoint = "";

        // ===================== UI log =====================
        private void Append(string msg)
        {
            Dispatcher.Invoke(() =>
            {
                TextBox_Log.AppendText($"[{DateTime.Now:HH:mm:ss.fff}] {msg}\r\n");
                TextBox_Log.ScrollToEnd();
            });
        }

        // ============================================================
        // Elevator Visual Params
        // ============================================================
        private const double Y_1F = 380;
        private const double Y_2F = 70;
        private const double MOVE_SPEED = 4;

        // Door: 0=닫힘, 1=열림
        private double _doorOpen01 = 0.0;
        private double _doorTarget01 = 0.0;
        private const double DOOR_SPEED = 0.05;
        private const double DOOR_MAX_GAP = 70;

        private double _carY = Y_1F;
        private double _targetY = Y_1F;

        // ===================== PLC mapping (ladder matched) =====================
        // Read-only states/flags (from PLC)
        private const int MX10 = 10; // 1F request
        private const int MX11 = 11; // door open cmd 1
        private const int MX12 = 12; // door close cmd 1
        private const int MX19 = 19; // arrived 1F

        private const int MX20 = 20; // 2F request
        private const int MX21 = 21; // door open cmd 2
        private const int MX22 = 22; // door close cmd 2
        private const int MX29 = 29; // arrived 2F

        private const int MX31 = 31; // emergency stop latched (write)
        private const int MX32 = 32; // door open button (write pulse)
        private const int MX33 = 33; // door close button (write pulse)

        // PC -> PLC "virtual input" pulses
        private const int MX13 = 13; // 1F call button
        private const int MX14 = 14; // 1F up button
        private const int MX23 = 23; // 2F call button
        private const int MX24 = 24; // 2F down button

        // MW40: current floor (optional)
        private const int MW40_OFFSET = 40;

        // ===== Door latch (UI-side) =====
        private bool _doorLatchedOpen = true;
        private bool _prevOpenCmd = false;
        private bool _prevCloseCmd = false;

        // 문 신호 HOLD (펄스 놓침 방지) - 연결 유지형으로 가면 값 줄여도 됨
        private DateTime _doorHoldUntil = DateTime.MinValue;
        private const int DOOR_HOLD_MS = 300;

        // 문이 '활짝 열려있는' 최소 유지 시간(닫힘 명령이 바로 와도 일정 시간은 OPEN 유지)
        private DateTime _doorMinOpenUntil = DateTime.MinValue;
        private const int DOOR_MIN_OPEN_MS = 1500;

        // ============================================================
        // Snapshot (PLC -> UI)
        // ============================================================
        private readonly object _snapLock = new object();
        private byte[] _mSnap = null;              // M0~M4 (5 bytes)
        private ushort _floorSnap = 0;             // MW40
        private DateTime _snapTime = DateTime.MinValue;
        private string _pollErr = null;

        private void GetSnapshot(out byte[] m, out ushort floor, out DateTime snapT, out string pollErr)
        {
            lock (_snapLock)
            {
                m = _mSnap;
                floor = _floorSnap;
                snapT = _snapTime;
                pollErr = _pollErr;
            }
        }

        // ============================================================
        // Persistent PLC Worker (B안: single thread + job queue)
        // ============================================================
        private Thread _plcThread;
        private volatile bool _plcRun = false;

        // UI thread -> PLC thread jobs
        private BlockingCollection<Action> _plcJobs =
            new BlockingCollection<Action>(new ConcurrentQueue<Action>());

        // PLC thread only
        private CommObject20 _drv = null;
        private readonly Stopwatch _plcClock = new Stopwatch();
        private readonly List<ScheduledOp> _scheduled = new List<ScheduledOp>();

        private const int PLC_POLL_MS = 30;   // 폴링 빠르게 (연결 유지형 기준)
        private const int PLC_RETRY_MS = 200; // 재연결 backoff

        private sealed class ScheduledOp
        {
            public long DueMs;
            public Action Action;
        }

        private void StartPlcPoller()
        {
            StopPlcPoller();

            if (!_connected || string.IsNullOrWhiteSpace(_endpoint))
                return;

            _plcRun = true;
            _plcThread = new Thread(() => PlcThreadMain(_endpoint))
            {
                IsBackground = true,
                Name = "PLC-Persistent-Worker"
            };
            // COM/ActiveX는 보통 STA가 안전한 편
            _plcThread.SetApartmentState(ApartmentState.STA);
            _plcThread.Start();
        }

        private void StopPlcPoller()
        {
            _plcRun = false;

            try { _plcJobs?.CompleteAdding(); } catch { }

            try
            {
                if (_plcThread != null && _plcThread.IsAlive)
                    _plcThread.Join(1200);
            }
            catch { }

            _plcThread = null;

            // 다음 Connect를 위해 새 큐로 재생성
            _plcJobs = new BlockingCollection<Action>(new ConcurrentQueue<Action>());
        }

        private void PlcThreadMain(string ep)
        {
            _plcClock.Reset();
            _plcClock.Start();

            while (_plcRun)
            {
                try
                {
                    // 1) connect (persist)
                    _drv = _factory.GetMLDPCommObject20(ep);
                    int ret = _drv.Connect("");
                    if (ret != 1)
                        throw new Exception($"Connect failed (ret={ret})");

                    lock (_snapLock) _pollErr = null;
                    Append($"PLC Connected (persistent) to {ep}");

                    long nextPoll = 0;

                    // 2) main loop
                    while (_plcRun)
                    {
                        // (a) run due scheduled ops (non-blocking pulses)
                        long now = _plcClock.ElapsedMilliseconds;
                        for (int i = _scheduled.Count - 1; i >= 0; i--)
                        {
                            if (_scheduled[i].DueMs <= now)
                            {
                                var act = _scheduled[i].Action;
                                _scheduled.RemoveAt(i);
                                try { act?.Invoke(); } catch (Exception ex) { lock (_snapLock) _pollErr = ex.Message; }
                            }
                        }

                        // (b) process queued jobs (writes, sync reads)
                        while (_plcJobs.TryTake(out var job))
                        {
                            try { job?.Invoke(); }
                            catch (Exception ex) { lock (_snapLock) _pollErr = ex.Message; }
                        }

                        // (c) poll
                        now = _plcClock.ElapsedMilliseconds;
                        if (now >= nextPoll)
                        {
                            nextPoll = now + PLC_POLL_MS;

                            byte[] m = ReadMBytes_NoReconnect(_drv, 0, 5);
                            ushort floor = ReadMWord_NoReconnect(_drv, MW40_OFFSET);

                            lock (_snapLock)
                            {
                                _mSnap = m;
                                _floorSnap = floor;
                                _snapTime = DateTime.Now;
                                _pollErr = (m == null) ? "ReadRandomDevice failed" : null;
                            }
                        }

                        Thread.Sleep(1);
                    }
                }
                catch (Exception ex)
                {
                    lock (_snapLock) _pollErr = ex.Message;
                    Append($"PLC ERR: {ex.Message}");

                    try { _drv?.Disconnect(); } catch { }
                    _drv = null;

                    Thread.Sleep(PLC_RETRY_MS);
                }
                finally
                {
                    try { _drv?.Disconnect(); } catch { }
                    _drv = null;
                }
            }

            try { _drv?.Disconnect(); } catch { }
            _drv = null;
        }

        // ========= Safe "call on PLC thread" helpers =========
        private Task<T> PlcCallAsync<T>(Func<CommObject20, T> func, int timeoutMs = 800)
        {
            if (!_connected || !_plcRun)
                return Task.FromException<T>(new InvalidOperationException("PLC not running"));

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            // NOTE: job must run on PLC thread
            try
            {
                _plcJobs.Add(() =>
                {
                    try
                    {
                        if (_drv == null) throw new InvalidOperationException("PLC not connected");
                        T res = func(_drv);
                        tcs.TrySetResult(res);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }

            return WithTimeout(tcs.Task, timeoutMs);
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, int timeoutMs)
        {
            var done = await Task.WhenAny(task, Task.Delay(timeoutMs));
            if (done != task) throw new TimeoutException($"PLC call timeout ({timeoutMs}ms)");
            return await task;
        }

        // ============================================================
        // DeviceInfo list cleanup (persistent connection에서는 누적 방지)
        // ============================================================
        private static void TryClearDeviceInfos(CommObject20 drv)
        {
            try { ((dynamic)drv).RemoveAll(); } catch { }
            try { ((dynamic)drv).RemoveAllDeviceInfo(); } catch { }
            try { ((dynamic)drv).ClearDeviceInfo(); } catch { }
        }

        private byte[] ReadMBytes_NoReconnect(CommObject20 drv, int startOffset, int count)
        {
            var buf = new byte[count];

            TryClearDeviceInfos(drv);

            var device = _factory.CreateDevice();
            device.ucDataType = (byte)'B';
            device.ucDeviceType = (byte)'M';
            device.lOffset = startOffset;
            device.lSize = count;
            drv.AddDeviceInfo(device);

            int ret = drv.ReadRandomDevice(buf);
            return (ret == 1) ? buf : null;
        }

        private ushort ReadMWord_NoReconnect(CommObject20 drv, int wordOffset)
        {
            var buf = new byte[2];

            TryClearDeviceInfos(drv);

            var device = _factory.CreateDevice();
            device.ucDataType = (byte)'W';
            device.ucDeviceType = (byte)'M';
            device.lOffset = wordOffset;
            device.lSize = 1;
            drv.AddDeviceInfo(device);

            int ret = drv.ReadRandomDevice(buf);
            if (ret != 1) return 0;

            return (ushort)(buf[0] | (buf[1] << 8));
        }

        private byte ReadMByte_NoReconnect(CommObject20 drv, int byteOffset)
        {
            var buf = new byte[1];

            TryClearDeviceInfos(drv);

            var device = _factory.CreateDevice();
            device.ucDataType = (byte)'B';
            device.ucDeviceType = (byte)'M';
            device.lOffset = byteOffset;
            device.lSize = 1;
            drv.AddDeviceInfo(device);

            int ret = drv.ReadRandomDevice(buf);
            return (ret == 1) ? buf[0] : (byte)0;
        }

        private int WriteMByte_NoReconnect(CommObject20 drv, int byteOffset, byte value)
        {
            var elem = new byte[] { value };

            TryClearDeviceInfos(drv);

            var device = _factory.CreateDevice();
            device.ucDataType = (byte)'B';
            device.ucDeviceType = (byte)'M';
            device.lOffset = byteOffset;
            device.lSize = 1;
            drv.AddDeviceInfo(device);

            return drv.WriteRandomDevice(elem);
        }

        private int WriteMWord_NoReconnect(CommObject20 drv, int wordOffset, ushort value)
        {
            var elem = new byte[] { (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF) };

            TryClearDeviceInfos(drv);

            var device = _factory.CreateDevice();
            device.ucDataType = (byte)'W';
            device.ucDeviceType = (byte)'M';
            device.lOffset = wordOffset;
            device.lSize = 1;
            drv.AddDeviceInfo(device);

            return drv.WriteRandomDevice(elem);
        }

        // ============================================================
        // MainWindow lifecycle
        // ============================================================
        private DispatcherTimer _elevTimer;

        public MainWindow()
        {
            InitializeComponent();

            Canvas.SetTop(CarRoot, _carY);
            ApplyDoorVisual(_doorOpen01);

            StartElevatorUiLoop();

            Closed += (_, __) =>
            {
                try { _elevTimer?.Stop(); } catch { }
                StopPlcPoller();
            };
        }

        // ================== 연결 ==================
        private void ButtonConnect_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var ip = (TextBox_Ip.Text ?? "").Trim();
                var portStr = (TextBox_Port.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(ip) || !int.TryParse(portStr, out int port))
                {
                    MessageBox.Show("IP/Port가 올바르지 않습니다.");
                    return;
                }

                var ep = $"{ip}:{port}";

                // 빠른 1회 연결 테스트 (사용자 피드백용)
                var drv = _factory.GetMLDPCommObject20(ep);
                int ret = drv.Connect("");
                try
                {
                    if (ret != 1)
                    {
                        MessageBox.Show($"연결 실패 (ret={ret})");
                        return;
                    }
                }
                finally { try { drv.Disconnect(); } catch { } }

                _endpoint = ep;
                _connected = true;

                Text_ConnState.Text = "Connected";
                Text_ConnState.Foreground = Brushes.LimeGreen;
                ButtonConnect.IsEnabled = false;
                ButtonDisconnect.IsEnabled = true;
                ButtonRead.IsEnabled = true;
                ButtonWrite.IsEnabled = true;
                Append($"Connected (test ok): {ep}");

                StartPlcPoller();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message);
            }
        }

        private void ButtonDisconnect_Click(object sender, RoutedEventArgs e)
        {
            _connected = false;
            Text_ConnState.Text = "Disconnected";
            Text_ConnState.Foreground = Brushes.Tomato;
            ButtonConnect.IsEnabled = true;
            ButtonDisconnect.IsEnabled = false;
            ButtonRead.IsEnabled = false;
            ButtonWrite.IsEnabled = false;
            Append("Disconnected");

            StopPlcPoller();

            lock (_snapLock)
            {
                _mSnap = null;
                _floorSnap = 0;
                _pollErr = "Disconnected";
                _snapTime = DateTime.Now;
            }
        }

        // ============================================================
        // Manual Read/Write (async via PLC thread)
        // ============================================================
        private bool ParseReadWriteInputs(out char dataType, out char deviceType, out int offset, out int size)
        {
            dataType = 'B'; deviceType = 'M'; offset = 0; size = 0;

            if (!(ComboBox_DataType.SelectedItem is ComboBoxItem dtItem) ||
                !(ComboBox_DeviceType.SelectedItem is ComboBoxItem devItem))
            {
                MessageBox.Show("DataType/DeviceType를 선택하세요.");
                return false;
            }

            dataType = dtItem.Content.ToString()[0];
            deviceType = devItem.Content.ToString()[0];

            if (!int.TryParse((TextBox_ByteOffset.Text ?? "").Trim(), out offset) || offset < 0)
            {
                MessageBox.Show("Offset이 올바르지 않습니다.");
                return false;
            }
            if (!int.TryParse((TextBox_Size.Text ?? "").Trim(), out size) || size <= 0)
            {
                MessageBox.Show("Size가 올바르지 않습니다. (B:바이트수 / W:워드수)");
                return false;
            }
            return true;
        }

        private ushort[] ParseWriteValues()
        {
            try
            {
                var s = (TextBox_WriteValues.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(s)) return null;

                var parts = s.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var list = new List<ushort>();

                foreach (var p0 in parts)
                {
                    var p = p0.Trim();
                    if (p.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ushort.TryParse(p.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out ushort hx))
                            list.Add(hx);
                        else return null;
                    }
                    else
                    {
                        if (int.TryParse(p, out int v) && v >= 0 && v <= 65535)
                            list.Add((ushort)v);
                        else return null;
                    }
                }

                return list.ToArray();
            }
            catch { return null; }
        }

        private async void ButtonRead_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_connected) { MessageBox.Show("먼저 Connect 하세요."); return; }

                if (!ParseReadWriteInputs(out char dt, out char dev, out int offset, out int size))
                    return;

                // 현재 구현은 엘리베이터 데모 기준으로 M 디바이스 중심. 다른 DeviceType도 지원하되,
                // 누적 DeviceInfo 문제 회피를 위해 ReadRandomDevice(AddDeviceInfo) 방식 사용.
                byte[] raw = await PlcCallAsync(drv =>
                {
                    TryClearDeviceInfos(drv);

                    if (dt == 'B')
                    {
                        var buf = new byte[size];

                        var device = _factory.CreateDevice();
                        device.ucDataType = (byte)'B';
                        device.ucDeviceType = (byte)dev;
                        device.lOffset = offset;
                        device.lSize = size;
                        drv.AddDeviceInfo(device);

                        int ret = drv.ReadRandomDevice(buf);
                        return (ret == 1) ? buf : null;
                    }
                    else // 'W'
                    {
                        var buf = new byte[size * 2];

                        var device = _factory.CreateDevice();
                        device.ucDataType = (byte)'W';
                        device.ucDeviceType = (byte)dev;
                        device.lOffset = offset;
                        device.lSize = size;
                        drv.AddDeviceInfo(device);

                        int ret = drv.ReadRandomDevice(buf);
                        return (ret == 1) ? buf : null;
                    }
                });

                if (raw == null)
                {
                    Append($"READ FAIL dt={dt} dev={dev} off={offset} size={size}");
                    return;
                }

                // print
                if (dt == 'B')
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < raw.Length; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append($"0x{raw[i]:X2}");
                    }
                    Append($"READ [B]{dev} off={offset} size={size} => {sb}");
                }
                else
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < raw.Length; i += 2)
                    {
                        ushort w = (ushort)(raw[i] | (raw[i + 1] << 8));
                        if (i > 0) sb.Append(", ");
                        sb.Append($"0x{w:X4}");
                    }
                    Append($"READ [W]{dev} off={offset} size={size} => {sb}");
                }
            }
            catch (Exception ex)
            {
                Append($"READ ERR: {ex.Message}");
            }
        }

        private async void ButtonWrite_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_connected) { MessageBox.Show("먼저 Connect 하세요."); return; }

                if (!ParseReadWriteInputs(out char dt, out char dev, out int offset, out int size))
                    return;

                var vals = ParseWriteValues();
                if (vals == null || vals.Length == 0)
                {
                    MessageBox.Show("WriteValues가 올바르지 않습니다. 예: 1,2,0x10");
                    return;
                }

                int ret = await PlcCallAsync(drv =>
                {
                    TryClearDeviceInfos(drv);

                    if (dt == 'B')
                    {
                        var buf = new byte[size];
                        for (int i = 0; i < size; i++)
                            buf[i] = (byte)(vals[Math.Min(i, vals.Length - 1)] & 0xFF);

                        var device = _factory.CreateDevice();
                        device.ucDataType = (byte)'B';
                        device.ucDeviceType = (byte)dev;
                        device.lOffset = offset;
                        device.lSize = size;
                        drv.AddDeviceInfo(device);

                        return drv.WriteRandomDevice(buf);
                    }
                    else
                    {
                        var buf = new byte[size * 2];
                        for (int i = 0; i < size; i++)
                        {
                            ushort w = vals[Math.Min(i, vals.Length - 1)];
                            buf[i * 2 + 0] = (byte)(w & 0xFF);
                            buf[i * 2 + 1] = (byte)((w >> 8) & 0xFF);
                        }

                        var device = _factory.CreateDevice();
                        device.ucDataType = (byte)'W';
                        device.ucDeviceType = (byte)dev;
                        device.lOffset = offset;
                        device.lSize = size;
                        drv.AddDeviceInfo(device);

                        return drv.WriteRandomDevice(buf);
                    }
                });

                Append($"WRITE dt={dt} dev={dev} off={offset} size={size} ret={ret}");
            }
            catch (Exception ex)
            {
                Append($"WRITE ERR: {ex.Message}");
            }
        }

        private void ButtonClearLog_Click(object sender, RoutedEventArgs e)
        {
            TextBox_Log.Clear();
        }

        // ============================================================
        // Elevator UI Tick (snapshot driven)
        // ============================================================
        private void StartElevatorUiLoop()
        {
            _elevTimer = new DispatcherTimer();
            _elevTimer.Interval = TimeSpan.FromMilliseconds(33); // smoother
            _elevTimer.Tick += (_, __) => ElevatorTick();
            _elevTimer.Start();
        }

        private void ElevatorTick()
        {
            try
            {
                bool demo = (CheckBox_DemoMode.IsChecked == true);

                if (demo)
                {
                    bool demoMoving = !NearlyEqual(_carY, _targetY, eps: 0.5);
                    _doorTarget01 = demoMoving ? 0.0 : 1.0;

                    _doorOpen01 = MoveTowards(_doorOpen01, _doorTarget01, DOOR_SPEED);
                    ApplyDoorVisual(_doorOpen01);

                    if (_doorOpen01 < 0.05)
                    {
                        _carY = MoveTowards(_carY, _targetY, MOVE_SPEED);
                        Canvas.SetTop(CarRoot, _carY);
                    }

                    Text_CarFloor.Text = (_carY < (Y_1F + Y_2F) / 2) ? "2F" : "1F";
                    return;
                }

                if (!_connected || string.IsNullOrWhiteSpace(_endpoint))
                {
                    Text_ElevState.Text = "No PLC";
                    return;
                }

                GetSnapshot(out byte[] m, out ushort floor, out DateTime snapT, out string pollErr);

                if (!string.IsNullOrWhiteSpace(pollErr))
                {
                    Text_ElevState.Text = "PLC ERR";
                    return;
                }

                if (m == null)
                {
                    Text_ElevState.Text = "Polling...";
                    return;
                }

                bool mx10 = GetBitFromBlock(m, MX10);
                bool mx11 = GetBitFromBlock(m, MX11);
                bool mx12 = GetBitFromBlock(m, MX12);
                bool mx19 = GetBitFromBlock(m, MX19);

                bool mx20 = GetBitFromBlock(m, MX20);
                bool mx21 = GetBitFromBlock(m, MX21);
                bool mx22 = GetBitFromBlock(m, MX22);
                bool mx29 = GetBitFromBlock(m, MX29);

                bool mx31 = GetBitFromBlock(m, MX31);

                bool openBtn = GetBitFromBlock(m, MX32);
                bool closeBtn = GetBitFromBlock(m, MX33);

                // ========= 목표층 결정 =========
                if (mx10 || mx19) _targetY = Y_1F;
                if (mx20 || mx29) _targetY = Y_2F;

                // ========= 문 신호 latch(상승엣지 + hold) =========
                bool openCmd = mx11 || mx21 || openBtn;
                bool closeCmd = mx12 || mx22 || closeBtn;

                bool openRise = (openCmd && !_prevOpenCmd);
                bool closeRise = (closeCmd && !_prevCloseCmd);
                _prevOpenCmd = openCmd;
                _prevCloseCmd = closeCmd;

                var now = DateTime.Now;
                if (openRise)
                {
                    _doorLatchedOpen = true;
                    _doorHoldUntil = now.AddMilliseconds(DOOR_HOLD_MS);
                    _doorMinOpenUntil = now.AddMilliseconds(DOOR_MIN_OPEN_MS);
                }
                if (closeRise)
                {
                    // 문이 열리자마자 닫힘 펄스가 들어오는 경우를 방지(최소 OPEN 유지)
                    if (now >= _doorMinOpenUntil)
                    {
                        _doorLatchedOpen = false;
                        _doorHoldUntil = now.AddMilliseconds(DOOR_HOLD_MS);
                    }
                }

                if (now < _doorHoldUntil)
                {
                    // keep latched
                }
                else
                {
                    // if PLC holds cmd, follow it
                    if (openCmd) _doorLatchedOpen = true;
                    if (closeCmd && now >= _doorMinOpenUntil) _doorLatchedOpen = false;
                }

                // 최소 OPEN 유지시간 동안에는 강제로 OPEN 타겟 유지
                if (now < _doorMinOpenUntil) _doorLatchedOpen = true;

                _doorTarget01 = _doorLatchedOpen ? 1.0 : 0.0;

                // ========= 문/이동 애니메이션 =========
                _doorOpen01 = MoveTowards(_doorOpen01, _doorTarget01, DOOR_SPEED);
                ApplyDoorVisual(_doorOpen01);

                bool moving = !NearlyEqual(_carY, _targetY, eps: 0.5);
                if (_doorOpen01 < 0.05)
                {
                    _carY = MoveTowards(_carY, _targetY, MOVE_SPEED);
                    Canvas.SetTop(CarRoot, _carY);
                }

                // ========= 표시 =========
                string floorText;
                if (floor == 1) floorText = "1F";
                else if (floor == 2) floorText = "2F";
                else floorText = (_carY < (Y_1F + Y_2F) / 2) ? "2F" : "1F";

                Text_CarFloor.Text = floorText;
                Text_ElevState.Text = moving ? "MOVING" : (_doorLatchedOpen ? "OPEN" : "CLOSE");
            }
            catch
            {
                // ignore UI tick errors
            }
        }

        // ============================================================
        // Helpers: visual and math
        // ============================================================
        private static double MoveTowards(double cur, double target, double maxDelta)
        {
            if (cur < target) return Math.Min(cur + maxDelta, target);
            return Math.Max(cur - maxDelta, target);
        }

        private static bool NearlyEqual(double a, double b, double eps = 1e-3) => Math.Abs(a - b) <= eps;

        private void ApplyDoorVisual(double open01)
        {
            double gap = DOOR_MAX_GAP * Math.Max(0.0, Math.Min(1.0, open01));

            // Left door slides left, right door slides right
            DoorLeft.Margin = new Thickness(0, 0, gap, 0);
            DoorRight.Margin = new Thickness(gap, 0, 0, 0);
        }

        private static bool GetBitFromBlock(byte[] block, int bitIndex)
        {
            int byteOff = bitIndex / 8;
            int bit = bitIndex % 8;
            if (block == null || byteOff < 0 || byteOff >= block.Length) return false;
            return ((block[byteOff] >> bit) & 0x1) == 1;
        }

        // ============================================================
        // Button -> PLC (B안: queue + scheduled pulse)
        // ============================================================
        private void EnqueuePulseMBit(int bitIndex, int pulseMs = 80)
        {
            if (!_connected || !_plcRun) return;

            // UI demo
            if (CheckBox_DemoMode.IsChecked == true)
            {
                if (bitIndex == MX13 || bitIndex == MX14) _targetY = Y_1F;
                else if (bitIndex == MX23 || bitIndex == MX24) _targetY = Y_2F;

                if (bitIndex == MX32) _doorLatchedOpen = true;
                if (bitIndex == MX33) _doorLatchedOpen = false;
                return;
            }

            try
            {
                _plcJobs.Add(() =>
                {
                    if (_drv == null) return;

                    // set bit now
                    SetBitInternal(_drv, bitIndex, true);

                    // schedule clear without blocking polling
                    long due = _plcClock.ElapsedMilliseconds + Math.Max(10, pulseMs);
                    _scheduled.Add(new ScheduledOp
                    {
                        DueMs = due,
                        Action = () => SetBitInternal(_drv, bitIndex, false)
                    });
                });
            }
            catch { }
        }

        private void SetBitInternal(CommObject20 drv, int bitIndex, bool on)
        {
            int byteOff = bitIndex / 8;
            int bit = bitIndex % 8;

            byte cur = ReadMByte_NoReconnect(drv, byteOff);
            byte next = on ? (byte)(cur | (1 << bit)) : (byte)(cur & ~(1 << bit));

            int ret = WriteMByte_NoReconnect(drv, byteOff, next);
            // 필요하면 로그:
            // Append($"BIT {(on ? "SET" : "CLR")} MX{bitIndex} ret={ret}");
        }

        private void EnqueueSetMBit(int bitIndex, bool on)
        {
            if (!_connected || !_plcRun) return;

            try
            {
                _plcJobs.Add(() =>
                {
                    if (_drv == null) return;
                    SetBitInternal(_drv, bitIndex, on);
                });
            }
            catch { }
        }

        private void ButtonMx13_1F_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX13);
        private void ButtonMx14_1FUp_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX14);
        private void ButtonMx23_2F_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX23);
        private void ButtonMx24_2FDown_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX24);

        private void ButtonMx32_DoorOpen_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX32);
        private void ButtonMx33_DoorClose_Click(object sender, RoutedEventArgs e) => EnqueuePulseMBit(MX33);

        private bool _esLatched = false;
        private void ButtonStop_Click(object sender, RoutedEventArgs e)
        {
            _esLatched = !_esLatched;
            if (CheckBox_DemoMode.IsChecked == true)
                return;

            EnqueueSetMBit(MX31, _esLatched);
            if (_esLatched == true)
                Append("Emergency Stop! ");
            else
                Append("RUN! ");
        }
    }
}
