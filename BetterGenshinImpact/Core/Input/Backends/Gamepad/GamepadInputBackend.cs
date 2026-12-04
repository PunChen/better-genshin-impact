using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.Service;
using Fischless.WindowsInput.Gamepad;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Core.Input.Backends.Gamepad;

/// <summary>
/// 手柄后端：使用 ViGEm 创建虚拟 Xbox360 手柄。
/// 需要游戏内切到手柄控制，并在本软件中同时开启手柄模式才会生效。
/// </summary>
public sealed class GamepadInputBackend : IInputBackend
{
    private readonly GamepadChannel _channel = new();

    public InputBackendKind Kind => InputBackendKind.Gamepad;

    public IInputChannel Foreground => _channel;

    public IInputChannel Background => _channel;

    public void ReleaseAll() => _channel.ReleaseAll();

    public void Dispose() => _channel.Dispose();

    /// <summary>
    /// 提前连接虚拟手柄，便于任务启动时在日志中暴露驱动问题
    /// </summary>
    public bool TryConnect() => _channel.TryConnect();

    /// <summary>
    /// 最近一次连接/操作失败的原因
    /// </summary>
    public string? LastError => _channel.LastError;

    /// <summary>
    /// 使用当前任务的手柄通道按一次指定按键（供 TpTask 等需要固定键位的场景使用）
    /// </summary>
    public void PressButton(GamepadButton button, int durationMs = 80) => _channel.PressButton(button, durationMs);

    /// <summary>
    /// 设置右摇杆并保持指定时间后归零（x/y 归一化到 -1..1）
    /// </summary>
    public void SetRightStick(double x, double y, int durationMs) => _channel.SetRightStick(x, y, durationMs);

    /// <summary>
    /// 持续保持右摇杆不归零（用于逐帧连续修正视角）
    /// </summary>
    public void HoldRightStick(double x, double y) => _channel.HoldRightStick(x, y);

    /// <summary>
    /// 释放右摇杆（归零）
    /// </summary>
    public void ReleaseRightStick() => _channel.ReleaseRightStick();

    /// <summary>
    /// 设置左摇杆并保持指定时间后归零（x/y 归一化到 -1..1），用于地图拖动/焦点移动
    /// </summary>
    public void SetLeftStick(double x, double y, int durationMs) => _channel.SetLeftStick(x, y, durationMs);

    /// <summary>
    /// 持续保持左摇杆不归零（用于角色持续移动）
    /// </summary>
    public void HoldLeftStick(double x, double y) => _channel.HoldLeftStick(x, y);

    /// <summary>
    /// 释放左摇杆（归零）
    /// </summary>
    public void ReleaseLeftStick() => _channel.ReleaseLeftStick();

    /// <summary>
    /// 向右（正角度）/向左（负角度）转动视角指定角度
    /// </summary>
    public void TurnByAngle(double degrees) => _channel.TurnByAngle(degrees);

    /// <summary>
    /// 设置页“测试按键”使用：聚焦游戏后临时连接虚拟手柄按一次
    /// </summary>
    public static bool TestButton(GamepadButton button, int durationMs, out string? error)
    {
        if (button == GamepadButton.None)
        {
            error = "未绑定按键";
            return false;
        }

        FocusGameWindow();

        using var transport = new Xbox360Transport();
        if (!transport.TryConnect())
        {
            error = transport.LastError;
            return false;
        }

        try
        {
            // 新建虚拟手柄后游戏需要一点时间识别设备
            Thread.Sleep(600);
            transport.SetButton(button, true);
            Thread.Sleep(Math.Max(120, durationMs));
            transport.SetButton(button, false);
            Thread.Sleep(100);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>
    /// 设置页“测试按键”使用：测试固定摇杆（左摇杆移动 / 右摇杆视角）
    /// </summary>
    public static bool TestStick(bool rightStick, double x, double y, int durationMs, out string? error)
    {
        FocusGameWindow();

        using var transport = new Xbox360Transport();
        if (!transport.TryConnect())
        {
            error = transport.LastError;
            return false;
        }

        try
        {
            Thread.Sleep(600);
            var (xAxis, yAxis) = rightStick
                ? (GamepadAxis.RightThumbX, GamepadAxis.RightThumbY)
                : (GamepadAxis.LeftThumbX, GamepadAxis.LeftThumbY);

            transport.SetAxis(xAxis, (short)Math.Clamp(x * short.MaxValue, short.MinValue, short.MaxValue));
            transport.SetAxis(yAxis, (short)Math.Clamp(y * short.MaxValue, short.MinValue, short.MaxValue));
            Thread.Sleep(Math.Max(120, durationMs));
            transport.SetAxis(xAxis, 0);
            transport.SetAxis(yAxis, 0);
            Thread.Sleep(100);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>
    /// 设置页“测试按键”使用：测试右摇杆转动指定角度
    /// </summary>
    public static bool TestTurn(double degrees, double millisecondsPerDegree, out int durationMs, out string? error)
    {
        if (Math.Abs(degrees) < 1)
        {
            durationMs = 0;
            error = "转动角度无效";
            return false;
        }

        durationMs = (int)Math.Clamp(Math.Abs(degrees) * Math.Max(1, millisecondsPerDegree), 30, 3000);
        return TestStick(true, Math.Sign(degrees), 0, durationMs, out error);
    }

    /// <summary>
    /// 设置页“测试按键”使用：右摇杆最大推送到指定时长，用于标定每毫秒转动角度
    /// </summary>
    public static bool TestTurnDuration(int durationMs, out string? error)
    {
        return TestStick(true, 1.0, 0, Math.Clamp(durationMs, 50, 2000), out error);
    }

    /// <summary>
    /// 设置页“测试按键”使用：测试组合键（修饰键 + 按键）
    /// </summary>
    public static bool TestCombo(GamepadButton modifier, GamepadButton button, int durationMs, out string? error, int modifierHoldMs = 30)
    {
        if (modifier == GamepadButton.None || button == GamepadButton.None)
        {
            error = "未绑定组合键";
            return false;
        }

        FocusGameWindow();

        using var transport = new Xbox360Transport();
        if (!transport.TryConnect())
        {
            error = transport.LastError;
            return false;
        }

        try
        {
            Thread.Sleep(600);
            transport.SetButton(modifier, true);
            Thread.Sleep(30);
            transport.SetButton(button, true);
            Thread.Sleep(Math.Max(120, durationMs));
            transport.SetButton(button, false);
            Thread.Sleep(20);
            transport.SetButton(modifier, false);
            Thread.Sleep(100);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>
    /// 设置页“测试按键”使用：测试快捷轮盘（按住修饰键 + 右摇杆方向）
    /// </summary>
    public static bool TestWheel(GamepadButton modifier, GamepadStickDirection direction, int holdMs, out string? error)
    {
        if (modifier == GamepadButton.None || direction == GamepadStickDirection.None)
        {
            error = "未绑定轮盘修饰键或方向";
            return false;
        }

        FocusGameWindow();

        using var transport = new Xbox360Transport();
        if (!transport.TryConnect())
        {
            error = transport.LastError;
            return false;
        }

        try
        {
            Thread.Sleep(600);
            var (x, y) = direction switch
            {
                GamepadStickDirection.Up => ((short)0, short.MaxValue),
                GamepadStickDirection.Down => ((short)0, (short)-short.MaxValue),
                GamepadStickDirection.Left => ((short)-short.MaxValue, (short)0),
                GamepadStickDirection.Right => (short.MaxValue, (short)0),
                GamepadStickDirection.UpLeft => ((short)(-0.7071 * short.MaxValue), (short)(0.7071 * short.MaxValue)),
                GamepadStickDirection.UpRight => ((short)(0.7071 * short.MaxValue), (short)(0.7071 * short.MaxValue)),
                GamepadStickDirection.DownLeft => ((short)(-0.7071 * short.MaxValue), (short)(-0.7071 * short.MaxValue)),
                GamepadStickDirection.DownRight => ((short)(0.7071 * short.MaxValue), (short)(-0.7071 * short.MaxValue)),
                _ => ((short)0, (short)0),
            };

            transport.SetButton(modifier, true);
            Thread.Sleep(60);
            transport.SetAxis(GamepadAxis.RightThumbX, x);
            transport.SetAxis(GamepadAxis.RightThumbY, y);
            Thread.Sleep(Math.Max(120, holdMs));
            transport.SetAxis(GamepadAxis.RightThumbX, 0);
            transport.SetAxis(GamepadAxis.RightThumbY, 0);
            Thread.Sleep(30);
            transport.SetButton(modifier, false);
            Thread.Sleep(100);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    private static void FocusGameWindow()
    {
        try
        {
            var context = TaskContext.Instance();
            var handle = context.IsInitialized ? context.GameHandle : IntPtr.Zero;
            if (handle == IntPtr.Zero)
            {
                foreach (var processName in new[] { "YuanShen", "GenshinImpact" })
                {
                    var process = System.Diagnostics.Process.GetProcessesByName(processName)
                        .FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
                    if (process is not null)
                    {
                        handle = process.MainWindowHandle;
                        break;
                    }
                }
            }

            if (handle != IntPtr.Zero)
            {
                SystemControl.FocusWindow(handle);
                Thread.Sleep(300);
            }
        }
        catch
        {
            // 聚焦失败不阻止测试，可能只是窗口已在前台
        }
    }
}

/// <summary>
/// 手柄通道：
/// <list type="bullet">
/// <item>覆盖 <see cref="SimulateAction"/>，把 <see cref="GIActions"/> 直接映射成手柄输入；</item>
/// <item>键盘按键按当前键位配置反查成 <see cref="GIActions"/> 再映射，兼容大量直接按键的旧代码；</item>
/// <item>鼠标移动映射到右摇杆，原始鼠标按键/坐标点击不支持（提示后忽略）。</item>
/// </list>
/// </summary>
internal sealed class GamepadChannel : InputChannelBase, IDisposable
{
    /// <summary>
    /// 按下后保持时间（毫秒），可通过配置修改
    /// </summary>
    private const int DefaultPressDurationMs = 60;

    /// <summary>
    /// 需要参与“键盘按键反查动作”的动作清单。
    /// 顺序有讲究：Space 同时可能是跳跃和推进对话，这里优先按对话推进处理。
    /// 移动方向（WASD）也在其中：键鼠宏回放、JS 脚本等直接按 WASD 的旧代码可以正确映射到左摇杆。
    /// </summary>
    private static readonly GIActions[] ReverseMappableActions =
    [
        // Space 同时可能是跳跃和推进对话，优先按“确认/推进对话”处理
        GIActions.Confirm,
        GIActions.SkipDialog,
        GIActions.Cancel,
        GIActions.PickUpOrInteract,
        GIActions.NormalAttack,
        GIActions.ElementalSkill,
        GIActions.ElementalBurst,
        GIActions.SprintKeyboard,
        GIActions.SprintMouse,
        GIActions.SwitchAimingMode,
        GIActions.Jump,
        GIActions.Drop,
        GIActions.QuickUseGadget,
        GIActions.ShortcutWheel,
        GIActions.SwitchToWalkOrRun,
        GIActions.InteractionInSomeMode,
        GIActions.MoveForward,
        GIActions.MoveBackward,
        GIActions.MoveLeft,
        GIActions.MoveRight,
        GIActions.SwitchMember1,
        GIActions.SwitchMember2,
        GIActions.SwitchMember3,
        GIActions.SwitchMember4,
        GIActions.SwitchMember5,
        GIActions.OpenMap,
        GIActions.OpenInventory,
        GIActions.OpenCharacterScreen,
        GIActions.OpenAdventurerHandbook,
        GIActions.OpenPartySetupScreen,
        GIActions.OpenPaimonMenu,
        GIActions.OpenChatScreen,
        GIActions.OpenQuestMenu,
        GIActions.OpenBattlePassScreen,
        GIActions.OpenTheEventsMenu,
        GIActions.QuestNavigation,
        GIActions.ElementalSight,
        GIActions.AbandonChallenge,
        GIActions.OpenCoOpScreen,
        GIActions.CheckTutorialDetails,
        GIActions.OpenWishScreen,
        GIActions.OpenFriendsScreen,
    ];

    private readonly object _sync = new();
    private readonly LeftStickState _leftStick = new();

    private Xbox360Transport? _transport;
    private bool _connectFailed;
    private bool _connectWarningLogged;

    private static GamepadConfig? Config => ConfigService.Config?.GamepadConfig;

    #region IInputChannel

    public override IInputChannel SimulateAction(GIActions action, KeyType type = KeyType.KeyPress)
    {
        var config = Config;
        if (config is null || !config.Enabled || !EnsureTransport())
        {
            // 未开启或驱动不可用：提示并忽略，避免误用键盘导致游戏输入错乱
            WarnUnsupported("手柄模式未启用或虚拟手柄不可用");
            return this;
        }

        if (GamepadActionMap.TryGetDirection(action, out _, out _))
        {
            SimulateDirection(action, type, config);
            return this;
        }

        if (GamepadActionMap.TryGetWheel(action, config, out var wheelModifier, out var wheelDirection))
        {
            SimulateWheel(wheelModifier, wheelDirection, config);
            return this;
        }

        if (GamepadActionMap.TryGetButton(action, config, out var button) && button != GamepadButton.None)
        {
            GamepadActionMap.TryGetModifier(action, config, out var modifier);
            var (modifierMode, buttonMode) = GamepadActionMap.GetPressModes(action, config);
            var pressDurationMs = action switch
            {
                GIActions.SwitchAimingMode => config.AimingPressDurationMs,
                GIActions.ShortcutWheel => config.ShortcutWheelPressDurationMs,
                _ => buttonMode == GamepadPressMode.Long ? config.LongPressDurationMs : config.PressDurationMs,
            };
            var modifierHoldMs = modifierMode == GamepadPressMode.Long ? config.LongPressDurationMs : 30;
            SimulateButton(button, modifier, type, config, pressDurationMs, modifierHoldMs);
            return this;
        }

        WarnUnsupported($"动作 {action} 没有绑定手柄按键");
        return this;
    }

    public override bool IsKeyDown(User32.VK key)
    {
        // 手柄输入没有对应的键盘按下状态；仍保留基类记录，便于释放逻辑复用
        return base.IsKeyDown(key);
    }

    public override void ReleaseAll()
    {
        lock (_sync)
        {
            _leftStick.Reset();
            try
            {
                _transport?.Reset();
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "释放手柄按键失败");
            }
        }

        base.ReleaseAll();
    }

    #endregion

    #region 原子操作

    protected override void OnKeyDown(User32.VK key)
    {
        if (!TryMapKey(key, out var action))
        {
            WarnUnsupported($"按键 {key}");
            return;
        }

        if (!TryExecute(action, KeyType.KeyDown))
        {
            WarnUnsupported($"动作 {action}");
        }
    }

    protected override void OnKeyUp(User32.VK key)
    {
        if (!TryMapKey(key, out var action))
        {
            WarnUnsupported($"按键 {key}");
            return;
        }

        if (!TryExecute(action, KeyType.KeyUp))
        {
            WarnUnsupported($"动作 {action}");
        }
    }

    protected override void OnKeyPress(User32.VK key)
    {
        // 直接走动作层，保证按下与抬起使用同一个手柄按键
        if (!TryMapKey(key, out var action))
        {
            WarnUnsupported($"按键 {key}");
            return;
        }

        if (!TryExecute(action, KeyType.KeyPress))
        {
            WarnUnsupported($"动作 {action}");
        }
    }

    protected override void OnMouseButton(InputMouseButton button, bool down)
    {
        // 鼠标中键 → 视角回正（默认右摇杆按下 R3）
        if (button == InputMouseButton.Middle)
        {
            var config = Config;
            if (config is { Enabled: true } && config.CameraRecenter != GamepadButton.None && EnsureTransport())
            {
                lock (_sync)
                {
                    _transport!.SetButton(config.CameraRecenter, down);

                    // 鼠标中键通常只有一次 down/up，按下后保持一小段时间保证游戏能识别
                    if (down)
                    {
                        Thread.Sleep(Math.Max(120, config.PressDurationMs));
                        _transport.SetButton(config.CameraRecenter, false);
                    }
                }

                return;
            }
        }

        // 手柄模式下无法做绝对坐标点击，避免误映射成攻击
        WarnUnsupported($"鼠标按键 {button}");
    }

    protected override void OnMoveBy(int dx, int dy)
    {
        var config = Config;
        if (config is null || !config.Enabled || !EnsureTransport())
        {
            WarnUnsupported("鼠标移动（手柄模式未启用或虚拟手柄不可用）");
            return;
        }

        // 鼠标右移 = 视角右转（右摇杆 X 正），鼠标下移 = 视角下看（右摇杆 Y 负）
        var sensitivity = Math.Max(1, config.RightStickSensitivity);
        var x = (short)Math.Clamp(dx * sensitivity, short.MinValue, short.MaxValue);
        var y = (short)Math.Clamp(-dy * sensitivity, short.MinValue, short.MaxValue);

        SetRightStickRaw(x, y, Math.Max(1, config.RightStickPulseMs));
    }

    public void PressButton(GamepadButton button, int durationMs)
    {
        if (!EnsureTransport())
        {
            return;
        }

        lock (_sync)
        {
            _transport!.SetButton(button, true);
            Thread.Sleep(Math.Max(1, durationMs));
            _transport.SetButton(button, false);
        }
    }

    /// <summary>
    /// 持续保持左摇杆不归零（用于角色持续移动）
    /// </summary>
    public void HoldLeftStick(double x, double y)
    {
        if (!EnsureTransport())
        {
            return;
        }

        var nx = (short)Math.Clamp(x * short.MaxValue, short.MinValue, short.MaxValue);
        var ny = (short)Math.Clamp(y * short.MaxValue, short.MinValue, short.MaxValue);
        lock (_sync)
        {
            _transport!.SetAxis(GamepadAxis.LeftThumbX, nx);
            _transport.SetAxis(GamepadAxis.LeftThumbY, ny);
        }
    }

    /// <summary>
    /// 释放左摇杆（归零）
    /// </summary>
    public void ReleaseLeftStick()
    {
        lock (_sync)
        {
            _transport?.SetAxis(GamepadAxis.LeftThumbX, 0);
            _transport?.SetAxis(GamepadAxis.LeftThumbY, 0);
        }
    }

    /// <summary>
    /// 持续保持右摇杆不归零（用于逐帧连续修正视角）
    /// </summary>
    public void HoldRightStick(double x, double y)
    {
        if (!EnsureTransport())
        {
            return;
        }

        var nx = (short)Math.Clamp(x * short.MaxValue, short.MinValue, short.MaxValue);
        var ny = (short)Math.Clamp(y * short.MaxValue, short.MinValue, short.MaxValue);
        lock (_sync)
        {
            _transport!.SetAxis(GamepadAxis.RightThumbX, nx);
            _transport.SetAxis(GamepadAxis.RightThumbY, ny);
        }
    }

    /// <summary>
    /// 释放右摇杆（归零）
    /// </summary>
    public void ReleaseRightStick()
    {
        lock (_sync)
        {
            _transport?.SetAxis(GamepadAxis.RightThumbX, 0);
            _transport?.SetAxis(GamepadAxis.RightThumbY, 0);
        }
    }

    /// <summary>
    /// 设置右摇杆并保持一段时间后归零（x/y 归一化到 -1..1）
    /// </summary>
    public void SetRightStick(double x, double y, int durationMs)
    {
        var nx = (short)Math.Clamp(x * short.MaxValue, short.MinValue, short.MaxValue);
        var ny = (short)Math.Clamp(y * short.MaxValue, short.MinValue, short.MaxValue);
        SetRightStickRaw(nx, ny, durationMs);
    }

    /// <summary>
    /// 设置左摇杆并保持一段时间后归零（x/y 归一化到 -1..1），用于地图拖动/焦点移动
    /// </summary>
    public void SetLeftStick(double x, double y, int durationMs)
    {
        var nx = (short)Math.Clamp(x * short.MaxValue, short.MinValue, short.MaxValue);
        var ny = (short)Math.Clamp(y * short.MaxValue, short.MinValue, short.MaxValue);

        lock (_sync)
        {
            if (_transport is null)
            {
                return;
            }

            _transport.SetAxis(GamepadAxis.LeftThumbX, nx);
            _transport.SetAxis(GamepadAxis.LeftThumbY, ny);
        }

        Thread.Sleep(Math.Max(1, durationMs));

        lock (_sync)
        {
            _transport?.SetAxis(GamepadAxis.LeftThumbX, 0);
            _transport?.SetAxis(GamepadAxis.LeftThumbY, 0);
        }
    }

    /// <summary>
    /// 向右（正角度）/向左（负角度）转动视角指定角度，按 <see cref="GamepadConfig.TurnMillisecondsPerDegree"/> 标定
    /// </summary>
    public void TurnByAngle(double degrees)
    {
        var config = Config;
        var msPerDegree = config?.TurnMillisecondsPerDegree ?? 6.0;
        if (msPerDegree <= 0)
        {
            msPerDegree = 6.0;
        }

        var duration = (int)Math.Clamp(Math.Abs(degrees) * msPerDegree, 30, 3000);
        var direction = Math.Sign(degrees);
        if (direction == 0)
        {
            return;
        }

        SetRightStick(direction, 0, duration);
    }

    private void SetRightStickRaw(short x, short y, int durationMs)
    {
        lock (_sync)
        {
            if (_transport is null)
            {
                return;
            }

            _transport.SetAxis(GamepadAxis.RightThumbX, x);
            _transport.SetAxis(GamepadAxis.RightThumbY, y);
        }

        Thread.Sleep(Math.Max(1, durationMs));

        lock (_sync)
        {
            _transport?.SetAxis(GamepadAxis.RightThumbX, 0);
            _transport?.SetAxis(GamepadAxis.RightThumbY, 0);
        }
    }

    protected override void OnMoveTo(double absX, double absY)
    {
        WarnUnsupported("鼠标绝对移动");
    }

    protected override void OnScroll(int clicks)
    {
        WarnUnsupported("鼠标滚轮");
    }

    #endregion

    #region 手柄操作

    private bool TryExecute(GIActions action, KeyType type)
    {
        var config = Config;
        if (config is null || !config.Enabled || !EnsureTransport())
        {
            return false;
        }

        if (GamepadActionMap.TryGetDirection(action, out _, out _))
        {
            SimulateDirection(action, type, config);
            return true;
        }

        if (GamepadActionMap.TryGetWheel(action, config, out var wheelModifier, out var wheelDirection))
        {
            SimulateWheel(wheelModifier, wheelDirection, config);
            return true;
        }

        if (GamepadActionMap.TryGetButton(action, config, out var button) && button != GamepadButton.None)
        {
            GamepadActionMap.TryGetModifier(action, config, out var modifier);
            var (modifierMode, buttonMode) = GamepadActionMap.GetPressModes(action, config);
            var pressDurationMs = action switch
            {
                GIActions.SwitchAimingMode => config.AimingPressDurationMs,
                GIActions.ShortcutWheel => config.ShortcutWheelPressDurationMs,
                _ => buttonMode == GamepadPressMode.Long ? config.LongPressDurationMs : config.PressDurationMs,
            };
            var modifierHoldMs = modifierMode == GamepadPressMode.Long ? config.LongPressDurationMs : 30;
            SimulateButton(button, modifier, type, config, pressDurationMs, modifierHoldMs);
            return true;
        }

        return false;
    }

    private void SimulateWheel(GamepadButton modifier, GamepadStickDirection direction, GamepadConfig config)
    {
        var (x, y) = DirectionToAxis(direction);
        lock (_sync)
        {
            var transport = _transport;
            if (transport is null)
            {
                return;
            }

            // 按住修饰键打开快捷轮盘 → 拨右摇杆选择 → 回中 → 松开修饰键确认
            transport.SetButton(modifier, true);
            Thread.Sleep(60);
            transport.SetAxis(GamepadAxis.RightThumbX, x);
            transport.SetAxis(GamepadAxis.RightThumbY, y);
            Thread.Sleep(Math.Max(60, config.WheelSelectionHoldMs));
            transport.SetAxis(GamepadAxis.RightThumbX, 0);
            transport.SetAxis(GamepadAxis.RightThumbY, 0);
            Thread.Sleep(30);
            transport.SetButton(modifier, false);
        }
    }

    private static (short X, short Y) DirectionToAxis(GamepadStickDirection direction)
    {
        const double diagonal = 0.7071;
        var (x, y) = direction switch
        {
            GamepadStickDirection.Up => (0, 1),
            GamepadStickDirection.Down => (0, -1),
            GamepadStickDirection.Left => (-1, 0),
            GamepadStickDirection.Right => (1, 0),
            GamepadStickDirection.UpLeft => (-diagonal, diagonal),
            GamepadStickDirection.UpRight => (diagonal, diagonal),
            GamepadStickDirection.DownLeft => (-diagonal, -diagonal),
            GamepadStickDirection.DownRight => (diagonal, -diagonal),
            _ => (0, 0),
        };

        return ((short)(x * short.MaxValue), (short)(y * short.MaxValue));
    }

    private void SimulateButton(GamepadButton button, GamepadButton modifier, KeyType type, GamepadConfig config, int pressDurationMs, int modifierHoldMs)
    {
        lock (_sync)
        {
            var transport = _transport;
            if (transport is null)
            {
                return;
            }

            var hasModifier = modifier != GamepadButton.None;
            switch (type)
            {
                case KeyType.KeyPress:
                    if (hasModifier)
                    {
                        transport.SetButton(modifier, true);
                        Thread.Sleep(Math.Max(1, modifierHoldMs));
                    }

                    transport.SetButton(button, true);
                    Thread.Sleep(Math.Max(1, pressDurationMs));
                    transport.SetButton(button, false);

                    if (hasModifier)
                    {
                        Thread.Sleep(20);
                        transport.SetButton(modifier, false);
                    }

                    break;
                case KeyType.KeyDown:
                    if (hasModifier)
                    {
                        transport.SetButton(modifier, true);
                        Thread.Sleep(Math.Max(1, modifierHoldMs));
                    }

                    transport.SetButton(button, true);
                    break;
                case KeyType.KeyUp:
                    transport.SetButton(button, false);
                    if (hasModifier)
                    {
                        transport.SetButton(modifier, false);
                    }

                    break;
                case KeyType.Hold:
                    if (hasModifier)
                    {
                        transport.SetButton(modifier, true);
                        Thread.Sleep(Math.Max(1, modifierHoldMs));
                    }

                    transport.SetButton(button, true);
                    Thread.Sleep(Math.Max(1000, pressDurationMs));
                    transport.SetButton(button, false);
                    if (hasModifier)
                    {
                        transport.SetButton(modifier, false);
                    }

                    break;
            }
        }
    }

    private void SimulateDirection(GIActions action, KeyType type, GamepadConfig config)
    {
        lock (_sync)
        {
            switch (type)
            {
                case KeyType.KeyPress:
                    _leftStick.Set(action, true);
                    ApplyLeftStick();
                    Thread.Sleep(GetDirectionHoldMs(action, config));
                    _leftStick.Set(action, false);
                    ApplyLeftStick();
                    break;
                case KeyType.KeyDown:
                    _leftStick.Set(action, true);
                    ApplyLeftStick();
                    break;
                case KeyType.KeyUp:
                    _leftStick.Set(action, false);
                    ApplyLeftStick();
                    break;
                case KeyType.Hold:
                    _leftStick.Set(action, true);
                    ApplyLeftStick();
                    Thread.Sleep(Math.Max(1000, GetDirectionHoldMs(action, config)));
                    _leftStick.Set(action, false);
                    ApplyLeftStick();
                    break;
            }
        }
    }

    private static int GetDirectionHoldMs(GIActions action, GamepadConfig config)
    {
        return action is GIActions.FocusUp or GIActions.FocusDown or GIActions.FocusLeft or GIActions.FocusRight
            or GIActions.ScrollUp or GIActions.ScrollDown
            ? Math.Max(1, config.UiNavigationPressMs)
            : Math.Max(1, config.PressDurationMs);
    }

    private void ApplyLeftStick()
    {
        if (_transport is null)
        {
            return;
        }

        var (x, y) = _leftStick.GetAxisValues();
        _transport.SetAxis(GamepadAxis.LeftThumbX, x);
        _transport.SetAxis(GamepadAxis.LeftThumbY, y);
    }

    #endregion

    #region 连接与反查

    /// <summary>
    /// 提前建立连接（任务启动时调用）
    /// </summary>
    public bool TryConnect() => EnsureTransport();

    /// <summary>
    /// 最近一次连接失败的原因
    /// </summary>
    public string? LastError => _transport?.LastError;

    private bool EnsureTransport()
    {
        lock (_sync)
        {
            if (_connectFailed && _transport is not null)
            {
                return false;
            }

            _transport ??= new Xbox360Transport();

            if (_transport.IsConnected)
            {
                return true;
            }

            if (_transport.TryConnect())
            {
                _connectFailed = false;
                return true;
            }

            _connectFailed = true;
            if (!_connectWarningLogged)
            {
                _connectWarningLogged = true;
                Logger.LogWarning("虚拟手柄连接失败，请确认已安装 ViGEmBus 驱动：{Error}", _transport.LastError);
            }

            return false;
        }
    }

    private static bool TryMapKey(User32.VK key, out GIActions action)
    {
        foreach (var candidate in ReverseMappableActions)
        {
            var keyId = candidate.ToActionKey();
            if (keyId is KeyId.None or KeyId.Unknown)
            {
                continue;
            }

            if (keyId.ToVK() == key)
            {
                action = candidate;
                return true;
            }
        }

        action = default;
        return false;
    }

    #endregion

    public void Dispose()
    {
        lock (_sync)
        {
            try
            {
                _transport?.Dispose();
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "释放虚拟手柄失败");
            }

            _transport = null;
        }
    }
}
