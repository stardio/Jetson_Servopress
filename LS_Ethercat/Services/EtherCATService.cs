using LS_Ethercat.NativeInterop;
using LS_Ethercat.L7NHServo;
using System.Runtime.InteropServices;
using System.Net.NetworkInformation;

namespace LS_Ethercat.Services;

public class EtherCATService : IDisposable
{
    // Toggle to force manual PDO mapping; default false (relies on ESI)
    private static readonly bool EnableManualPdoMapping = true;
    // Toggle to apply Distributed Clocks configuration; default true
    private static readonly bool EnableDc = false;
    private readonly object _soemLock = new();

    private bool _isInitialized;
    private byte[] _ioMap = new byte[4096];
    private GCHandle _ioMapHandle;
    private Task? _cyclicTask;
    private CancellationTokenSource? _cts;
    
    // [변경] 3축 지원을 위한 배열 구조
    public const int AxisCount = 3;
    private CancellationTokenSource?[] _moveCts = new CancellationTokenSource?[AxisCount];
    private ushort[] _controlWords = new ushort[AxisCount];
    private bool[] _isReadingErrorCode = new bool[AxisCount];
    private int _activeAxisCount = 0; // 실제 연결되어 활성화된 축 수
    public int ActiveAxisCount => _activeAxisCount; // [추가] UI 바인딩용 속성
    public double SpeedOverride { get; set; } = 100.0; // [추가] 속도 오버라이드 (0~100%)
    public ServoParameters[] AxesParameters { get; } = Enumerable.Range(0, AxisCount).Select(_ => new ServoParameters()).ToArray();

    public ServoStatus[] AxesStatus { get; } = Enumerable.Range(0, AxisCount).Select(_ => new ServoStatus()).ToArray();
    
    public uint[] DigitalInputs { get; } = new uint[AxisCount];
    public uint[] DigitalOutputs { get; } = new uint[AxisCount];
    public int[] ActualVelocities { get; } = new int[AxisCount];
    public short[] ActualTorques { get; } = new short[AxisCount];
    
    private readonly object _logLock = new();
    private readonly List<string> _logs = new();
    public List<string> Logs { get { lock (_logLock) return new List<string>(_logs); } }
    public bool IsConnected => _isInitialized;
    public event Action? OnStatusUpdated;

    public string GetDriveStatusSummary(int axis) => $"Statusword: 0x{AxesStatus[axis].Statusword:X4} ,, Controlword: 0x{_controlWords[axis]:X4} ,, Error Code: 0x{AxesStatus[axis].ErrorCode:X4}";

    public void AddLogEntry(string msg) => AddLog(msg);

    public List<NetworkAdapter> GetNetworkAdapters()
    {
        AddLog("네트워크 어댑터 검색 중...");
        List<NetworkAdapter> adapters;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            adapters = NpcapInterop.GetNetworkAdapters();
        }
        else
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select((n, idx) => new NetworkAdapter
                {
                    Index = idx,
                    Name = n.Name,
                    Description = n.Description
                })
                .ToList();
        }

        AddLog($"발견된 어댑터: {adapters.Count}개");
        return adapters;
    }

    public async Task<bool> ConnectAsync(string adapterName)
    {
        return await Task.Run(async () =>
        {
            try
            {
                AddLog($"EtherCAT 연결 시도 (IF: {adapterName})");
                int initResult = SoemInterop.ec_init(adapterName);
                AddLog($"ec_init 결과: {initResult}");
                if (initResult <= 0)
                {
                    AddLog("❌ 초기화 실패");
                    return false;
                }
                _isInitialized = true;
                AddLog("✅ 초기화 성공");

                int slaveCount = SoemInterop.ec_config_init(0);
                AddLog($"슬레이브: {slaveCount}개");
                
                // [수정] 슬레이브 수가 부족해도 연결 진행
                _activeAxisCount = (slaveCount > AxisCount) ? AxisCount : slaveCount;

                if (slaveCount < AxisCount)
                {
                    AddLog($"⚠️ 경고: 슬레이브 수가 부족합니다. (발견: {slaveCount}, 설정: {AxisCount}) - 연결된 드라이브만 제어합니다.");
                }
                
                if (_activeAxisCount == 0)
                {
                    AddLog("❌ 연결된 슬레이브가 없습니다.");
                    Disconnect();
                    return false;
                }

                // [수정] 드라이브 통신 상태를 확실하게 리셋합니다 (INIT -> PRE-OP)
                // 이 과정이 없으면 일부 드라이브는 Mailbox(SDO)가 활성화되지 않을 수 있습니다.
                AddLog("드라이브 상태 리셋 (INIT -> PRE-OP)...");
                
                // 1. Force INIT
                SoemInterop.ec_slave_set_state(0, (ushort)EcState.EC_STATE_INIT);
                SoemInterop.ec_writestate(0);
                await Task.Delay(200); // Wait for INIT processing

                // 2. Force PRE-OP
                SoemInterop.ec_slave_set_state(0, (ushort)EcState.EC_STATE_PRE_OP);
                SoemInterop.ec_writestate(0);
                
                // 3. Wait for PRE-OP
                if (!EnsureState(EcState.EC_STATE_PRE_OP, 2000))
                    AddLog("⚠️ PRE-OP 강제 전환 타임아웃 (통신 시도 계속)");

                // Explicit PDO mapping to match manual: RxPDO(0x1600) = Controlword, Target Position; TxPDO(0x1A00) = Statusword, Position/Velocity Actual
                if (EnableManualPdoMapping)
                {
                    for (int i = 0; i < _activeAxisCount; i++)
                    {
                        if (!ConfigurePdoMapping((ushort)(i + 1)))
                        {
                            AddLog($"❌ Axis {i + 1} PDO 수동 매핑 실패 - 연결을 중단합니다.");
                            Disconnect();
                            return false;
                        }
                    }
                }

                // Map PDO
                // [Fix] Pin the IO map in memory so SOEM can safely access it via the pointer stored during config_map
                if (_ioMapHandle.IsAllocated) _ioMapHandle.Free();
                _ioMapHandle = GCHandle.Alloc(_ioMap, GCHandleType.Pinned);

                SoemInterop.ec_config_map(_ioMap);
                AddLog("PDO 매핑 완료");

                // Configure Distributed Clock (DC)
                if (EnableDc)
                {
                    lock (_soemLock) SoemInterop.ec_configdc();
                    AddLog("DC 설정 완료");
                }
                else
                {
                    AddLog("DC 설정 건너뜀 (EnableDc=false)");
                }

                // [수정] 상태 전환 전에 주기적 통신(PDO 전송)을 먼저 시작해야 합니다.
                // 드라이브의 Watchdog 및 DC 동기화를 위해 필수적입니다.
                StartCyclicTask();
                
                // DC 동기화 및 PLL 안정화를 위해 잠시 대기
                await Task.Delay(200);

                // Ensure we are in PRE-OP and state is updated
                lock (_soemLock) SoemInterop.ec_statecheck(0, 2, 50000);

                // Pre-check: read Statusword / Error code via SDO
                LogSlaveState("PRE-OP 상태 확인");

                ushort sdoSw = ReadU16(1, 0x6041, 0x00); // Check Axis 1 only for log
                ushort sdoErr = ReadU16(1, 0x603F, 0x00);
                ushort alStatus = GetHardwareAlStatus(1);
                AddLog($"SDO Statusword=0x{sdoSw:X4}, ErrorCode=0x{sdoErr:X4}, ALStatus=0x{alStatus:X4}");

                // [수정] 상태 전환 전 에러 비트(0x10)가 설정되어 있다면 Ack를 보냅니다.
                lock (_soemLock) SoemInterop.ec_readstate();
                int curState = SoemInterop.ec_slave_state(0);
                if ((curState & 0x10) != 0)
                {
                    AddLog($"⚠️ 에러 비트 감지 (상태: 0x{curState:X2}), Error Ack 전송...");
                    lock (_soemLock)
                    {
                        SoemInterop.ec_slave_set_state(0, (ushort)((curState & 0x0F) | 0x10)); // Ack bit (Bit 4)
                        SoemInterop.ec_writestate(0);
                    }
                    await Task.Delay(100);
                }

                // [추가] SAFE_OP 진입 전 Sync Manager(SM) 설정 상태 검증
                VerifySyncManagerConfiguration(1);

                // Request SAFE_OP state
                AddLog("SAFE_OP 요청 중...");
                int wstate;
                lock (_soemLock)
                {
                    SoemInterop.ec_slave_set_state(0, 4); // Set desired state to SAFE_OP
                    wstate = SoemInterop.ec_writestate(0);  // Write state request to slaves
                }
                AddLog($"writestate 결과: {wstate}");
                LogSlaveState("SAFE_OP 요청 직후");
                
                // Wait for SAFE_OP
                int cnt = 0;
                int scRet = 0;
                while (cnt < 200)
                {
                    lock (_soemLock) scRet = SoemInterop.ec_statecheck(0, 4, 50000);
                    int currentState = SoemInterop.ec_slave_state(0);
                    if (currentState == 4) break;
                    System.Threading.Thread.Sleep(10);
                    cnt++;
                }
                
                int finalStateSafe = SoemInterop.ec_slave_state(0);
                AddLog($"statecheck 반환: {scRet}, 최종 상태: 0x{finalStateSafe:X2}");
                if (finalStateSafe != 4)
                {
                    alStatus = GetHardwareAlStatus(1);
                    AddLog($"❌ SAFE_OP 진입 실패 (AL Status Code: 0x{alStatus:X4}) - 상세 에러 코드(0x0134) 확인 필요");
                    if (alStatus == 0x001E)
                    {
                        AddLog("💡 0x001E: Invalid SM Out Configuration -> PDO 매핑 설정이 드라이브 사양과 일치하지 않습니다.");
                        AddLog("   (해결책: EnableManualPdoMapping=false로 설정하거나, 매핑 객체 인덱스/크기를 확인하세요)");
                    }
                    Disconnect();
                    return false;
                }
                AddLog("✅ SAFE_OP 진입");

                // [수정] OP 진입 전 Sync Manager Watchdog 안정화를 위해 PDO Burst 전송
                AddLog("OP 진입 전 통신 안정화 (Burst)...");
                for (int i = 0; i < 50; i++)
                {
                    lock (_soemLock)
                    {
                        SoemInterop.ec_send_processdata();
                        SoemInterop.ec_receive_processdata(1000);
                    }
                    System.Threading.Thread.Sleep(1);
                }

                // Request OPERATIONAL state
                AddLog("OPERATIONAL 요청 중...");
                lock (_soemLock)
                {
                    SoemInterop.ec_slave_set_state(0, 8); // Set desired state to OPERATIONAL
                    wstate = SoemInterop.ec_writestate(0);  // Write state request to slaves
                }
                AddLog($"writestate 결과: {wstate}");
                LogSlaveState("OP 요청 직후");
                
                // Wait for OPERATIONAL
                cnt = 0;
                while (cnt < 200)
                {
                    lock (_soemLock) SoemInterop.ec_statecheck(0, 8, 50000);
                    int currentState = SoemInterop.ec_slave_state(0);
                    if (currentState == 8) break;
                    System.Threading.Thread.Sleep(10);
                    cnt++;
                }
                
                int finalStateOp = SoemInterop.ec_slave_state(0);
                if (finalStateOp != 8)
                {
                    AddLog($"❌ OPERATIONAL 진입 실패 (현재 상태: 0x{finalStateOp:X2})");
                    alStatus = GetHardwareAlStatus(1);
                    AddLog($"❌ OPERATIONAL 진입 실패 (현재 상태: 0x{finalStateOp:X2}, AL Status: 0x{alStatus:X4})");
                    Disconnect();
                    return false;
                }
                AddLog("✅ OPERATIONAL");

                StartCyclicTask();
                return true;
            }
            catch (Exception ex)
            {
                AddLog($"❌ 예외: {ex.GetType().Name} - {ex.Message}");
                Disconnect();
                return false;
            }
        });
    }

    public void Disconnect()
    {
        StopCyclicTask();
        if (_isInitialized)
        {
            SoemInterop.ec_close();
            _isInitialized = false;
            AddLog("연결 종료");
        }

        if (_ioMapHandle.IsAllocated)
            _ioMapHandle.Free();
    }

    private void StartCyclicTask()
    {
        _cts = new CancellationTokenSource();
        _cyclicTask = Task.Run(async () =>
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                try
                {
                    lock (_soemLock)
                    {
                        unsafe
                        {
                            fixed (byte* p = _ioMap)
                            {
                                // [변경] 3축 루프 처리
                                // 가정: ec_config_map은 Output을 먼저 배치하고 Input을 배치함.
                                // 각 축당 6바이트(Control 2 + TargetPos 4) Output, 6바이트(Status 2 + ActualPos 4) Input
                                // Output Offset: Axis 0 -> 0, Axis 1 -> 6, Axis 2 -> 12
                                // Input Offset:  Axis 0 -> 18, Axis 1 -> 24, Axis 2 -> 30 (Total Output 18 bytes 뒤)
                                
                                int outputBase = 0;
                                int inputBase = _activeAxisCount * 6; 

                                for (int i = 0; i < _activeAxisCount; i++)
                                {
                                    // Write RxPDO (Master -> Slave)
                                    *(ushort*)(p + outputBase + (i * 6)) = _controlWords[i];
                                    *(int*)(p + outputBase + (i * 6) + 2) = AxesStatus[i].TargetPosition;
                                }

                                // Send & Receive
                                SoemInterop.ec_send_processdata();
                                SoemInterop.ec_receive_processdata(2000);

                                for (int i = 0; i < _activeAxisCount; i++)
                                {
                                    // Read TxPDO (Slave -> Master)
                                    // [수정] TxPDO 크기 변경: 6바이트 -> 12바이트 (Status 2 + Pos 4 + Vel 4 + Tor 2)
                                    int offset = inputBase + (i * 12);
                                    ushort sw = *(ushort*)(p + offset);
                                    AxesStatus[i].Statusword = sw;
                                    AxesStatus[i].CurrentPosition = *(int*)(p + offset + 2);
                                    ActualVelocities[i] = *(int*)(p + offset + 6);
                                    ActualTorques[i] = *(short*)(p + offset + 10);
                                    AxesStatus[i].LastUpdate = DateTime.Now;
                                    UpdateStatusFlags(i, sw);
                                }
                            }
                        }

                        // [변경] 각 축별 에러 코드 자동 조회
                        for (int i = 0; i < _activeAxisCount; i++)
                        {
                            if (AxesStatus[i].IsFault && AxesStatus[i].ErrorCode == 0 && !_isReadingErrorCode[i])
                            {
                                int axisIdx = i;
                                _isReadingErrorCode[axisIdx] = true;
                                Task.Run(async () =>
                                {
                                    try { await ReadStatusAsync(axisIdx); }
                                    catch (Exception ex) { AddLog($"❌ 상태 조회 오류: {ex.Message}"); }
                                    finally { _isReadingErrorCode[axisIdx] = false; }
                                });
                            }
                        }
                    }
                    OnStatusUpdated?.Invoke();
                    // [수정] DC 모드에서는 주기가 중요하므로 딜레이를 최소화 (1ms 목표)
                    await Task.Delay(1, _cts.Token);
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException)
                    {
                        AddLog($"❌ Cyclic Task Error: {ex.Message}");
                    }
                }
            }
        });
    }

    private void StopCyclicTask()
    {
        _cts?.Cancel();
        _cyclicTask?.Wait(1000);
        _cts?.Dispose();
    }

    // [UI 요청] 간소화된 제어 버튼을 위한 고수준 메서드

    public async Task ServoOnAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        await EnableServoSequenceAsync(axis);
    }

    public async Task ServoOffAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        AddLog($"[Axis {axis}] 서보 OFF (Shutdown) 요청...");
        _controlWords[axis] = 6; // Shutdown (Ready to Switch On 상태로 전환)
        await Task.Delay(100);
        
        // 상태가 여전히 Operation Enabled라면 강제 Disable
        if (AxesStatus[axis].State == DriveState.OperationEnabled || AxesStatus[axis].State == DriveState.SwitchedOn)
        {
             _controlWords[axis] = 0; // Disable Voltage
             AddLog($"[Axis {axis}] 서보 OFF (Disable Voltage) 강제 전환");
        }
        AddLog($"✅ [Axis {axis}] 서보 OFF 완료");
    }

    public async Task FaultResetAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        AddLog($"[Axis {axis}] Fault Reset 시퀀스 시작...");
        // 1. Reset Bit (Bit 7) On (Rising Edge)
        _controlWords[axis] |= 0x80;
        await Task.Delay(200);
        // 2. Reset Bit Off
        _controlWords[axis] &= 0xFF7F; // Clear Bit 7
        AddLog($"[Axis {axis}] Fault Reset 신호 전송 완료 (결과 확인 필요)");
    }

    // 내부 시퀀스용 메서드 (UI 직접 호출 지양)
    private void SendShutdown(int axis) { _controlWords[axis] = 6; }
    private void SendSwitchOn(int axis) { _controlWords[axis] = 7; }
    private void SendEnableOperation(int axis) { _controlWords[axis] = 15; }
    private void SendFaultReset(int axis) { _controlWords[axis] = 128; }

    public async Task EnableServoSequenceAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        ushort slave = (ushort)(axis + 1);
        // CRITICAL: Set Operation Mode FIRST before state transitions
        AddLog($"[Axis {axis}] Operation Mode 설정 중 (CSP = 8)...");
        byte[] mode = [8];  // 8 = Cyclic Synchronous Position
        int wkc;
        lock (_soemLock)
        {
            wkc = SoemInterop.ec_SDOwrite(slave, 0x6060, 0, 0, 1, mode, 5000000);
        }
        if (wkc <= 0)
        {
            AddLog($"❌ [Axis {axis}] Operation Mode 설정 실패");
            return;
        }
        await Task.Delay(300);  // Wait for mode to stabilize

        // [Safety] Sync Target Position to Current Position to prevent jump
        AxesStatus[axis].TargetPosition = AxesStatus[axis].CurrentPosition;
        AddLog($"[Axis {axis}] Target Position 초기화: {AxesStatus[axis].TargetPosition}");

        AddLog($"[Axis {axis}] 서보 ON 시퀀스 시작...");
        // 1) Fault reset if needed
        if (AxesStatus[axis].IsFault)
        {
            AddLog($"[Axis {axis}] Fault Reset 진행...");
            SendFaultReset(axis);
            if (!await WaitForStateAsync(axis, DriveState.SwitchOnDisabled, 2000))
            {
                AddLog($"❌ [Axis {axis}] Fault Reset 실패");
                return;
            }
        }

        // 2) Shutdown -> Ready to Switch On
        SendShutdown(axis);
        if (!await WaitForStateAsync(axis, DriveState.ReadyToSwitchOn, 2000))
        {
            AddLog($"❌ [Axis {axis}] Ready to Switch On 도달 실패");
            return;
        }

        // 3) Switch On -> Switched On
        SendSwitchOn(axis);
        if (!await WaitForStateAsync(axis, DriveState.SwitchedOn, 2000))
        {
            AddLog($"❌ [Axis {axis}] Switched On 도달 실패");
            return;
        }

        // 4) Enable Operation -> Operation Enabled
        SendEnableOperation(axis);
        if (!await WaitForStateAsync(axis, DriveState.OperationEnabled, 2000))
        {
            AddLog($"❌ [Axis {axis}] Operation Enabled 도달 실패");
            return;
        }
        AddLog($"✅ [Axis {axis}] 서보 ON 시퀀스 완료");
    }

    public async Task<bool> PerformHomingAsync(int axis)
    {
        if (axis >= _activeAxisCount) return false;
        ushort slave = (ushort)(axis + 1);
        AddLog($"🏠 [Axis {axis}] 원점 복귀(Homing) 시퀀스 시작...");

        // 1. Operation Mode = 6 (Homing)
        if (!WriteU8(slave, 0x6060, 0, 6))
        {
            AddLog($"❌ [Axis {axis}] Homing Mode 설정 실패");
            return false;
        }

        // [추가] Homing Method 명시적 설정 (35 = 현재 위치를 원점으로 설정)
        // 이 설정이 없으면 드라이브 기본값(보통 33/34: Z상 검출)으로 동작하여 모터가 회전할 수 있음
        if (!WriteU8(slave, 0x6098, 0, 35))
        {
            AddLog($"❌ [Axis {axis}] Homing Method(0x6098) 설정 실패");
            return false;
        }
        
        // 모드 변경 대기
        await Task.Delay(200);
        if (ReadU8(slave, 0x6061, 0) != 6)
        {
            AddLog($"❌ [Axis {axis}] Homing Mode 전환 확인 실패");
            return false;
        }

        // 2. Start Homing (Controlword Bit 4)
        // Enable Operation (0xF) + Start Homing (0x10) = 0x1F
        _controlWords[axis] = 0x1F;
        AddLog($"[Axis {axis}] Homing 시작 명령 전송...");

        // 3. Wait for Completion
        // Statusword: Bit 12 (Homing Attained), Bit 13 (Homing Error)
        for (int i = 0; i < 300; i++) // 30 seconds timeout
        {
            if (AxesStatus[axis].IsFault)
            {
                AddLog($"❌ [Axis {axis}] Homing 중 Fault 발생");
                return false;
            }
            if ((AxesStatus[axis].Statusword & 0x2000) != 0) // Bit 13: Homing Error
            {
                AddLog($"❌ [Axis {axis}] Homing Error 발생");
                return false;
            }
            if ((AxesStatus[axis].Statusword & 0x1000) != 0) // Bit 12: Homing Attained
            {
                AddLog($"✅ [Axis {axis}] 원점 복귀 완료 (Homing Attained)");
                _controlWords[axis] = 0x0F; // Stop Homing bit, keep enabled

                // [수정] Homing 완료 후 위치 제어(CSP) 모드로 복귀해야 다시 이동 가능
                // 1. 현재 위치를 목표 위치로 동기화 (급발진 방지)
                AxesStatus[axis].TargetPosition = AxesStatus[axis].CurrentPosition;

                // 2. CSP 모드(8)로 전환
                AddLog($"[Axis {axis}] CSP 모드(8)로 복귀 중...");
                if (WriteU8(slave, 0x6060, 0, 8))
                {
                    await Task.Delay(200); // 모드 전환 대기
                }
                else AddLog($"❌ [Axis {axis}] CSP 모드 설정 실패");

                return true;
            }
            await Task.Delay(100);
        }
        AddLog($"❌ [Axis {axis}] Homing 타임아웃");
        return false;
    }

    public void SetTargetPosition(int axis, int position) => AxesStatus[axis].TargetPosition = position;

    public async Task ReadStatusAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        ushort slave = (ushort)(axis + 1);
        AddLog($"🔍 [Axis {axis}] 상세 상태 조회 (SDO)...");
        byte[] data = new byte[2];
        int size = 2;
        
        // 1. Error Code (0x603F)
        lock (_soemLock) SoemInterop.ec_SDOread(slave, 0x603F, 0, 0, ref size, data, 100000);
        ushort errCode = BitConverter.ToUInt16(data, 0);
        AxesStatus[axis].ErrorCode = errCode;

        // 2. AL Status Code
        ushort alStatus = GetHardwareAlStatus(slave);

        AddLog($"[Axis {axis}] ErrorCode: 0x{errCode:X4}, ALStatus: 0x{alStatus:X4}");
        AddLog($"[Axis {axis}] {GetDriveStatusSummary(axis)} ,, OpMode: {ReadU8(slave, 0x6061, 0)}");
    }

    public async Task ReadDigitalIoAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        ushort slave = (ushort)(axis + 1);
        
        await Task.Run(() => 
        {
            DigitalInputs[axis] = ReadU32(slave, 0x60FD, 0x01);
            DigitalOutputs[axis] = ReadU32(slave, 0x60FE, 0x01);
        });
    }

    public async Task ApplyParametersAsync(int axis)
    {
        if (axis >= _activeAxisCount)
        {
            AddLog($"❌ [Axis {axis}] 연결되지 않은 축입니다.");
            return;
        }

        ushort slave = (ushort)(axis + 1);
        var p = AxesParameters[axis];
        
        AddLog($"[Axis {axis}] 파라미터(SDO) 쓰기 시작...");

        bool ok = true;
        // 1. Gear Ratio (0x6091)
        ok &= WriteU32(slave, 0x6091, 0x01, p.GearRatioNum);
        ok &= WriteU32(slave, 0x6091, 0x02, p.GearRatioDen);
        
        // 2. Profile Accel/Decel (0x6083, 0x6084)
        ok &= WriteU32(slave, 0x6083, 0x00, p.ProfileAccel);
        ok &= WriteU32(slave, 0x6084, 0x00, p.ProfileDecel);

        // 3. Software Position Limit (0x607D) - INT32 cast to UINT32
        ok &= WriteU32(slave, 0x607D, 0x01, unchecked((uint)p.SoftLimitMin));
        ok &= WriteU32(slave, 0x607D, 0x02, unchecked((uint)p.SoftLimitMax));

        // 4. Max Torque (0x6072)
        ok &= WriteU16(slave, 0x6072, 0x00, p.MaxTorque);

        if (ok) AddLog($"✅ [Axis {axis}] 파라미터 적용 완료");
        else AddLog($"⚠️ [Axis {axis}] 일부 파라미터 적용 실패 (로그 확인)");
    }

    public async Task ReadParametersAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;
        ushort slave = (ushort)(axis + 1);
        var p = AxesParameters[axis];
        
        AddLog($"[Axis {axis}] 파라미터(SDO) 읽기 시작...");

        // 1. Gear Ratio (0x6091)
        p.GearRatioNum = ReadU32(slave, 0x6091, 0x01);
        p.GearRatioDen = ReadU32(slave, 0x6091, 0x02);
        
        // 2. Profile Accel/Decel (0x6083, 0x6084)
        p.ProfileAccel = ReadU32(slave, 0x6083, 0x00);
        p.ProfileDecel = ReadU32(slave, 0x6084, 0x00);

        // 3. Software Position Limit (0x607D)
        p.SoftLimitMin = (int)ReadU32(slave, 0x607D, 0x01);
        p.SoftLimitMax = (int)ReadU32(slave, 0x607D, 0x02);

        // 4. Max Torque (0x6072)
        p.MaxTorque = ReadU16(slave, 0x6072, 0x00);

        AddLog($"✅ [Axis {axis}] 파라미터 읽기 완료");
    }

    public async Task SaveParametersToEepromAsync(int axis)
    {
        if (axis >= _activeAxisCount) return;

        // [개선] 저장 버튼 클릭 시 현재 UI 값을 먼저 드라이브에 적용(Apply)합니다.
        // 이를 통해 사용자가 Apply를 누르는 것을 깜빡해도 변경된 값이 저장되도록 합니다.
        await ApplyParametersAsync(axis);

        ushort slave = (ushort)(axis + 1);
        AddLog($"[Axis {axis}] EEPROM 저장 요청 (0x1010:01)...");
        
        // 0x65766173 = 'save' (Little Endian)
        if (WriteU32(slave, 0x1010, 0x01, 0x65766173))
        {
             AddLog($"✅ [Axis {axis}] EEPROM 저장 완료 (전원 재인가 시 유지됨)");
        }
        else
        {
             AddLog($"❌ [Axis {axis}] EEPROM 저장 실패");
        }
    }

    // [Auto Mode Logic]
    public int CurrentSequenceStep { get; private set; } = -1;
    public int CurrentLoopCount { get; private set; } = 0;
    public int TotalLoopCount { get; private set; } = 0;
    private bool _stopSequenceRequested;
    private bool _pauseSequenceRequested;
    private TaskCompletionSource? _pauseTcs;

    public async Task StartSequenceAsync(List<MotionStep> steps, int loopCount)
    {
        if (_activeAxisCount == 0) 
        {
            AddLog("❌ 연결된 축이 없어 시퀀스를 시작할 수 없습니다.");
            return;
        }
        
        _stopSequenceRequested = false;
        _pauseSequenceRequested = false;
        _pauseTcs = null;

        TotalLoopCount = loopCount;
        CurrentLoopCount = 0;

        AddLog($"[Auto] 시퀀스 시작 (총 {steps.Count} 단계, 반복: {(loopCount == 0 ? "무한" : loopCount + "회")})");

        try 
        {
            int currentLoop = 0;
            while (!_stopSequenceRequested)
            {
                if (loopCount > 0 && currentLoop >= loopCount) break;
                currentLoop++;
                CurrentLoopCount = currentLoop;
                OnStatusUpdated?.Invoke();
                if (loopCount == 0 || loopCount > 1) AddLog($"[Auto] --- Loop {currentLoop} ---");

                foreach (var step in steps)
                {
                    if (_stopSequenceRequested) break;

                    // Handle Pause
                    if (_pauseSequenceRequested)
                    {
                        AddLog($"[Auto] 일시 정지 중...");
                        _pauseTcs = new TaskCompletionSource();
                        await _pauseTcs.Task;
                        _pauseTcs = null;
                        AddLog($"[Auto] 재개됨");
                    }
                    
                    if (_stopSequenceRequested) break;

                    await ExecuteStepAsync(step);
                }
            }
        }
        catch (Exception ex)
        {
            AddLog($"[Auto] Sequence Error: {ex.Message}");
        }
        finally
        {
            CurrentSequenceStep = -1;
            CurrentLoopCount = 0;
            TotalLoopCount = 0;
            AddLog("[Auto] 시퀀스 종료");
            OnStatusUpdated?.Invoke();
        }
    }

    public async Task ExecuteStepAsync(MotionStep step)
    {
        CurrentSequenceStep = step.StepNo;
        OnStatusUpdated?.Invoke();

        AddLog($"[Auto] Step {step.StepNo} 이동 시작 (Vel:{step.Velocity})...");

        // [추가] DI 대기 로직
        if (step.UseDiWait && _activeAxisCount > 0)
        {
            // [변경] Bit No와 State를 사용하여 마스크와 목표값 계산
            uint mask = (uint)(1 << step.DiWaitBit);
            uint targetVal = (step.DiWaitState == 1) ? mask : 0;

            AddLog($"[Auto] Step {step.StepNo} DI 대기 중 (Bit: {step.DiWaitBit}, State: {step.DiWaitState})...");
            while (!_stopSequenceRequested)
            {
                // Axis 0 (Slave 1)의 DI 읽기 (0x60FD:01 - Physical Inputs)
                // SDO Polling 방식 (100ms 주기)
                uint currentDi = ReadU32(1, 0x60FD, 0x01);
                
                if ((currentDi & mask) == targetVal)
                {
                    AddLog($"[Auto] DI 조건 만족 (Current: 0x{currentDi:X})");
                    break;
                }
                await Task.Delay(100);
            }
            if (_stopSequenceRequested) return;
        }

        // [추가] 이동 전 DO 제어 (Axis 0 기준)
        if (_activeAxisCount > 0) await SetDigitalOutputAsync(0, step.DoBefore);

        var tasks = new List<Task>();
        // 각 축별 Target이 설정되어 있다고 가정. 
        if (_activeAxisCount > 0) tasks.Add(MoveToPositionAsync(0, step.TargetX, step.Velocity));
        if (_activeAxisCount > 1) tasks.Add(MoveToPositionAsync(1, step.TargetY, step.Velocity));
        if (_activeAxisCount > 2) tasks.Add(MoveToPositionAsync(2, step.TargetZ, step.Velocity));

        await Task.WhenAll(tasks);

        if (step.DwellTimeMs > 0)
        {
            AddLog($"[Auto] Dwell {step.DwellTimeMs}ms...");
            await Task.Delay(step.DwellTimeMs);
        }

        // [추가] 이동 후 DO 제어 (Axis 0 기준)
        if (_activeAxisCount > 0) await SetDigitalOutputAsync(0, step.DoAfter);
    }

    public void StopSequence()
    {
        _stopSequenceRequested = true;
        _pauseTcs?.TrySetResult(); // Unblock pause
        for(int i=0; i<_activeAxisCount; i++) StopMotion(i);
        AddLog("[Auto] 시퀀스 정지 요청됨");
    }

    public void PauseSequence() => _pauseSequenceRequested = true;

    public void ResumeSequence()
    {
        _pauseSequenceRequested = false;
        _pauseTcs?.TrySetResult();
    }

    public async Task MoveToPositionAsync(int axis, int targetPos, int velocity)
    {
        if (axis >= _activeAxisCount) 
        {
            AddLog($"❌ [Axis {axis}] 연결되지 않은 축입니다.");
            return;
        }
        if (!AxesStatus[axis].IsOperationEnabled)
        {
            AddLog($"❌ [Axis {axis}] 서보가 켜져있지 않습니다 (Operation Enabled 필요)");
            return;
        }

        // 기존 이동 명령이 있다면 취소
        _moveCts[axis]?.Cancel();
        _moveCts[axis] = new CancellationTokenSource();
        var token = _moveCts[axis]!.Token;

        AddLog($"[Axis {axis}] 이동 시작: {AxesStatus[axis].TargetPosition} -> {targetPos} (속도: {velocity})");
        
        // 현재 지령 위치에서 시작 (튀는 현상 방지)
        double currentProfilePos = AxesStatus[axis].TargetPosition; 

        try
        {
            while (true)
            {
                if (token.IsCancellationRequested) break;

                // [수정] 실시간 오버라이드 적용
                double effectiveVel = velocity * (SpeedOverride / 100.0);
                double step = effectiveVel / 1000.0;
                if (step < 0) step = 0;

                double dist = targetPos - currentProfilePos;

                // 도착 판정: 남은 거리가 step 이내이고, step이 0이 아니거나 이미 목표점일 때
                if (Math.Abs(dist) <= step && step > 0)
                {
                    currentProfilePos = targetPos;
                    AxesStatus[axis].TargetPosition = (int)currentProfilePos;
                    break;
                }
                if (dist == 0) break;

                if (dist > 0) currentProfilePos += step;
                else currentProfilePos -= step;

                AxesStatus[axis].TargetPosition = (int)currentProfilePos;
                await Task.Delay(1, token);
            }
            
            if (!token.IsCancellationRequested)
            {
                AxesStatus[axis].TargetPosition = targetPos;
                AddLog($"✅ [Axis {axis}] 이동 완료");
            }
        }
        catch (OperationCanceledException) { /* 무시 */ }
    }

    public async Task SetDigitalOutputAsync(int axis, uint value)
    {
        if (axis >= _activeAxisCount) return;
        ushort slave = (ushort)(axis + 1);
        
        await Task.Run(() => 
        {
            // 0x60FE:02 (Physical Output Mask) - 출력을 허용하도록 마스크 설정 (All 1)
            WriteU32(slave, 0x60FE, 0x02, 0xFFFFFFFF);
            // 0x60FE:01 (Physical Outputs) - 실제 출력 값 쓰기
            WriteU32(slave, 0x60FE, 0x01, value);
        });
    }

    public async Task JogMoveAsync(int axis, int velocity, bool positive)
    {
        if (axis >= _activeAxisCount)
        {
            AddLog($"❌ [Axis {axis}] 연결되지 않은 축입니다.");
            return;
        }
        if (!AxesStatus[axis].IsOperationEnabled)
        {
            AddLog($"❌ [Axis {axis}] 서보가 켜져있지 않습니다 (Operation Enabled 필요)");
            return;
        }

        // 기존 이동 명령 취소
        _moveCts[axis]?.Cancel();
        _moveCts[axis] = new CancellationTokenSource();
        var token = _moveCts[axis]!.Token;

        AddLog($"[Axis {axis}] Jog {(positive ? "+" : "-")} 시작 (속도: {velocity})");

        double currentProfilePos = AxesStatus[axis].TargetPosition;

        try
        {
            while (!token.IsCancellationRequested)
            {
                // [수정] 실시간 오버라이드 적용
                double effectiveVel = velocity * (SpeedOverride / 100.0);
                double step = effectiveVel / 1000.0;

                if (positive) currentProfilePos += step;
                else currentProfilePos -= step;

                AxesStatus[axis].TargetPosition = (int)currentProfilePos;
                await Task.Delay(1, token);
            }
        }
        catch (OperationCanceledException) { /* 정지됨 */ }
    }

    public void StopMotion(int axis)
    {
        if (axis >= _activeAxisCount) return;
        // 이동 루프 취소
        _moveCts[axis]?.Cancel();
        AxesStatus[axis].TargetPosition = AxesStatus[axis].CurrentPosition;
        AddLog($"🛑 [Axis {axis}] 즉시 정지 (Target = Current)");
    }

    private void AddLog(string msg)
    {
        lock (_logLock)
        {
            _logs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            if (_logs.Count > 100) _logs.RemoveAt(0);
        }
    }

    public void Dispose() => Disconnect();

    private void UpdateStatusFlags(int axis, ushort sw)
    {
        var st = AxesStatus[axis];
        st.IsReadyToSwitchOn = (sw & (1 << 0)) != 0;
        st.IsSwitchedOn = (sw & (1 << 1)) != 0;
        st.IsOperationEnabled = (sw & (1 << 2)) != 0;
        st.IsFault = (sw & (1 << 3)) != 0;
        
        // [추가] Fault 상태가 해제되면 ErrorCode도 초기화
        if (!st.IsFault) st.ErrorCode = 0;

        st.IsVoltageEnabled = (sw & (1 << 4)) != 0;
        st.IsQuickStop = (sw & (1 << 5)) != 0;
        st.IsSwitchOnDisabled = (sw & (1 << 6)) != 0;
        st.IsWarning = (sw & (1 << 7)) != 0;
        st.IsRemote = (sw & (1 << 9)) != 0;
        st.IsTargetReached = (sw & (1 << 10)) != 0;
        st.IsInternalLimitActive = (sw & (1 << 11)) != 0;
        st.IsOpModeSpecific = (sw & (1 << 12)) != 0;
        st.IsAbsPositionValid = (sw & (1 << 14)) != 0;
        st.IsProcedureBusy = (sw & (1 << 15)) != 0;

        st.State = DecodeDriveState(sw);
    }

    private DriveState DecodeDriveState(ushort sw)
    {
        if (Matches(sw, 0x004F, 0x0000)) return DriveState.NotReadyToSwitchOn;
        if (Matches(sw, 0x004F, 0x0040)) return DriveState.SwitchOnDisabled;
        if (Matches(sw, 0x006F, 0x0021)) return DriveState.ReadyToSwitchOn;
        if (Matches(sw, 0x006F, 0x0023)) return DriveState.SwitchedOn;
        if (Matches(sw, 0x006F, 0x0027)) return DriveState.OperationEnabled;
        if (Matches(sw, 0x006F, 0x0007)) return DriveState.QuickStopActive;
        if (Matches(sw, 0x004F, 0x000F)) return DriveState.FaultReactionActive;
        if (Matches(sw, 0x004F, 0x0008)) return DriveState.Fault;
        return DriveState.Unknown;
    }

    private static bool Matches(ushort sw, ushort mask, ushort value) => (sw & mask) == value;

    private async Task<bool> WaitForStateAsync(int axis, DriveState target, int timeoutMs)
    {
        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalMilliseconds < timeoutMs)
        {
            var state = AxesStatus[axis].State;
            if (state == target) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private bool ConfigurePdoMapping(ushort slave)
    {
        AddLog("⚠️ 기존 PDO 할당 강제 초기화 시작...");

        // 0. 에러 상태(0x12 등)인 경우 Ack를 보내서 정상 PRE-OP로 복구 시도
        SoemInterop.ec_readstate();
        ushort currentState = (ushort)SoemInterop.ec_slave_state(slave);
        if ((currentState & 0x10) != 0) // 에러 비트가 있다면
        {
            AddLog($"⚠️ 에러 비트 감지 (상태: 0x{currentState:X2}), Error Ack 전송...");
            SoemInterop.ec_slave_set_state(slave, (ushort)(currentState | 0x80)); // State + Error Ack
            SoemInterop.ec_writestate(slave);
            System.Threading.Thread.Sleep(100);
        }

        // [1단계] 드라이브를 편집 가능 상태로 만들기 (가장 중요)
        // 이 코드가 실행되어야 로그의 '할당 개수 4'가 '0'으로 바뀝니다.
        if (!WriteU8(slave, 0x1C12, 0x00, 0)) { AddLog("❌ SM2(Rx) 초기화 실패"); return false; }
        if (!WriteU8(slave, 0x1C13, 0x00, 0)) { AddLog("❌ SM3(Tx) 초기화 실패"); return false; }
        AddLog("✅ SM 할당 초기화 성공 (편집 모드 진입)");

        // [안정화] 내부 메모리 처리 대기
        System.Threading.Thread.Sleep(50);

        // [2단계] 새로운 통신 명부(0x1600, 0x1A00) 작성
        // RxPDO (0x1600) 구성: Controlword(16bit) + Target Position(32bit)
        if (!WriteU8(slave, 0x1600, 0x00, 0)) return false; // 기존 매핑 삭제
        if (!WriteU32(slave, 0x1600, 0x01, 0x60400010)) return false;
        if (!WriteU32(slave, 0x1600, 0x02, 0x607A0020)) return false;
        if (!WriteU8(slave, 0x1600, 0x00, 2)) return false; // 2개 객체 확정

        // TxPDO (0x1A00) 구성: Statusword(16bit) + Actual Position(32bit) + Actual Velocity(32bit) + Actual Torque(16bit)
        if (!WriteU8(slave, 0x1A00, 0x00, 0)) return false; // 기존 매핑 삭제
        if (!WriteU32(slave, 0x1A00, 0x01, 0x60410010)) return false;
        if (!WriteU32(slave, 0x1A00, 0x02, 0x60640020)) return false;
        if (!WriteU32(slave, 0x1A00, 0x03, 0x606C0020)) return false; // Velocity
        if (!WriteU32(slave, 0x1A00, 0x04, 0x60770010)) return false; // Torque
        if (!WriteU8(slave, 0x1A00, 0x00, 4)) return false; // 4개 객체 확정

        // [3단계] 작성한 명부를 드라이브에 등록
        if (!WriteU16(slave, 0x1C12, 0x01, 0x1600)) return false; // Rx 등록
        if (!WriteU16(slave, 0x1C13, 0x01, 0x1A00)) return false; // Tx 등록

        // [안정화] 등록 후 확정 전 대기
        System.Threading.Thread.Sleep(50);

        // [4단계] "이제 1개의 명부를 사용해!" 라고 확정
        // 이 코드가 실행되면 로그의 '할당 개수'가 1로 바뀌어야 합니다.
        if (!WriteU8(slave, 0x1C12, 0x00, 1)) return false;
        if (!WriteU8(slave, 0x1C13, 0x00, 1)) return false;

        AddLog("✅ L7NH 표준 PDO 매핑 설정 완료");
        // [검증] 설정된 값이 제대로 들어갔는지 즉시 확인
        byte cntRx = ReadU8(slave, 0x1C12, 0x00);
        ushort valRx = ReadU16(slave, 0x1C12, 0x01);
        byte cntTx = ReadU8(slave, 0x1C13, 0x00);
        ushort valTx = ReadU16(slave, 0x1C13, 0x01);

        if (cntRx != 1 || valRx != 0x1600 || cntTx != 1 || valTx != 0x1A00)
        {
            AddLog($"❌ PDO 매핑 검증 실패: Rx(Cnt={cntRx}, Val=0x{valRx:X4}), Tx(Cnt={cntTx}, Val=0x{valTx:X4})");
            return false;
        }

        AddLog("✅ L7NH 표준 PDO 매핑 설정 및 검증 완료");
        return true;
    }

    private bool EnsureState(EcState target, int timeout)
    {
        int w, scret;
        lock (_soemLock)
        {
            SoemInterop.ec_slave_set_state(0, (ushort)target);
            w = SoemInterop.ec_writestate(0);
            scret = SoemInterop.ec_statecheck(0, (ushort)target, timeout);
        }
        int st = SoemInterop.ec_slave_state(0);
        AddLog($"EnsureState 요청={(int)target}, writestate={w}, statecheck={scret}, 현재=0x{st:X2}");
        return st == (int)target;
    }

    private void VerifySyncManagerConfiguration(ushort slave)
    {
        AddLog("🔍 Sync Manager(SM) 설정 검증 (0x1C12, 0x1C13)...");
        // Read SM2 (Output/RxPDO) Assignment
        byte count = ReadU8(slave, 0x1C12, 0x00);
        AddLog($"  SM2(RxPDO) 할당 개수: {count}");
        for (byte i = 1; i <= count; i++)
        {
            ushort pdoIndex = ReadU16(slave, 0x1C12, i);
            AddLog($"    SM2[{i}] -> 0x{pdoIndex:X4}");
        }

        // Read SM3 (Input/TxPDO) Assignment
        count = ReadU8(slave, 0x1C13, 0x00);
        AddLog($"  SM3(TxPDO) 할당 개수: {count}");
        for (byte i = 1; i <= count; i++)
        {
            ushort pdoIndex = ReadU16(slave, 0x1C13, i);
            AddLog($"    SM3[{i}] -> 0x{pdoIndex:X4}");
        }
    }

    private bool WriteU8(ushort slave, ushort index, byte subIndex, byte value)
    {
        var data = new[] { value };
        return SdoWriteWithRetry(slave, index, subIndex, 0, 1, data, "u8");
    }

    private bool WriteU16(ushort slave, ushort index, byte subIndex, ushort value)
    {
        var data = BitConverter.GetBytes(value);
        return SdoWriteWithRetry(slave, index, subIndex, 0, 2, data, "u16");
    }

    private bool WriteU32(ushort slave, ushort index, byte subIndex, uint value)
    {
        var data = BitConverter.GetBytes(value);
        return SdoWriteWithRetry(slave, index, subIndex, 0, 4, data, "u32");
    }

    private byte ReadU8(ushort slave, ushort index, byte subIndex)
    {
        byte[] data = new byte[4]; // Safety buffer to prevent overflow
        int size = 1;
        int wkc;
        lock (_soemLock)
        {
            wkc = SoemInterop.ec_SDOread(slave, index, subIndex, 0, ref size, data, 500000);
        }
        if (wkc <= 0)
        {
            AddLog($"SDO Read 실패: 0x{index:X4}:{subIndex} (u8) WKC={wkc}");
            return 0;
        }
        return data[0];
    }

    private ushort ReadU16(ushort slave, ushort index, byte subIndex)
    {
        byte[] data = new byte[4]; // Safety buffer
        int size = 2;
        int wkc;
        lock (_soemLock)
        {
            wkc = SoemInterop.ec_SDOread(slave, index, subIndex, 0, ref size, data, 500000);
        }
        if (wkc <= 0)
        {
            AddLog($"SDO Read 실패: 0x{index:X4}:{subIndex} (u16) WKC={wkc}");
            return 0;
        }
        return BitConverter.ToUInt16(data, 0);
    }

    private uint ReadU32(ushort slave, ushort index, byte subIndex)
    {
        byte[] data = new byte[4];
        int size = 4;
        int wkc;
        lock (_soemLock)
        {
            wkc = SoemInterop.ec_SDOread(slave, index, subIndex, 0, ref size, data, 500000);
        }
        if (wkc <= 0)
        {
            AddLog($"SDO Read 실패: 0x{index:X4}:{subIndex} (u32) WKC={wkc}");
            return 0;
        }
        return BitConverter.ToUInt32(data, 0);
    }

    private bool SdoWriteWithRetry(ushort slave, ushort index, byte subIndex, byte CA, int size, byte[] data, string label)
    {
        const int retry = 5;
        for (int i = 1; i <= retry; i++) 
        {
            int wkc = 0;
            lock (_soemLock)
            {
                wkc = SoemInterop.ec_SDOwrite(slave, index, subIndex, CA, size, data, 1000000);
            }
            if (wkc > 0) return true;

            AddLog($"SDO Write 재시도 {i}/{retry}: 0x{index:X4}:{subIndex} ({label}) WKC={wkc}");
            // lock (_soemLock) SoemInterop.ec_statecheck(0, (ushort)EcState.EC_STATE_PRE_OP, 50000); // 불필요한 체크 제거
            Thread.Sleep(100);
        }
        AddLog($"❌ SDO Write 실패: 0x{index:X4}:{subIndex} ({label})");
        return false;
    }

    private void LogSlaveState(string label)
    {
        lock (_soemLock) SoemInterop.ec_readstate();
        int st = SoemInterop.ec_slave_state(0);
        AddLog($"{label}: 슬레이브 상태=0x{st:X2}");
    }

    private ushort GetHardwareAlStatus(ushort slave)
    {
        // ec_slave_ptr이 없으므로 FPRD(Configured Address Read)를 사용하여
        // 레지스터 0x0134(AL Status Code)를 직접 읽습니다.
        // SOEM은 기본적으로 Slave 1부터 0x1001, 0x1002... 주소를 할당합니다.
        ushort configAdr = (ushort)(0x1000 + slave);
        byte[] data = new byte[2];
        int wkc = 0;
        try
        {
            lock (_soemLock) wkc = SoemInterop.ec_FPRD(configAdr, 0x0134, 2, data, 10000);
        }
        catch (EntryPointNotFoundException) { return 0; }

        if (wkc > 0) 
            return BitConverter.ToUInt16(data, 0);
        
        AddLog($"⚠️ AL Status Read Failed (WKC={wkc})");
        return 0;
    }
}

public class ServoParameters
{
    public uint GearRatioNum { get; set; } = 1;
    public uint GearRatioDen { get; set; } = 1;
    public uint ProfileAccel { get; set; } = 10000;
    public uint ProfileDecel { get; set; } = 10000;
    // 기본값: 범위 제한 없음 (INT32 Min/Max)
    public int SoftLimitMin { get; set; } = int.MinValue; 
    public int SoftLimitMax { get; set; } = int.MaxValue;
    public ushort MaxTorque { get; set; } = 3000; // 300.0%
}

public class MotionStep
{
    public int StepNo { get; set; }
    public int TargetX { get; set; }
    public int TargetY { get; set; }
    public int TargetZ { get; set; }
    public int Velocity { get; set; } = 10000;
    public int DwellTimeMs { get; set; } = 0;
    public uint DoBefore { get; set; } = 0; // [추가] 이동 전 DO 출력 값
    public uint DoAfter { get; set; } = 0;  // [추가] 이동 후 DO 출력 값
    public bool UseDiWait { get; set; } = false; // [추가] DI 대기 사용 여부
    public int DiWaitBit { get; set; } = 0;      // [추가] DI 대기 비트 번호 (0~31)
    public int DiWaitState { get; set; } = 1;    // [추가] DI 대기 상태 (0 or 1)
}