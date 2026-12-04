using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.GameTask;
using Fischless.WindowsInput.Gamepad;
using Wpf.Ui.Controls;
using BetterGenshinImpact.Genshin.Settings;
using CommunityToolkit.Mvvm.Input;
using static Vanara.PInvoke.User32;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class KeyBindingsSettingsPageViewModel : ViewModel
{
    private readonly ILogger<KeyBindingsSettingsPageViewModel> _logger;
    private readonly IConfigService _configService;

    /// <summary>
    /// 配置文件
    /// </summary>
    private readonly KeyBindingsConfig _config;
    private readonly GenshinStartConfig _genshinStartConfig;

    public sealed record GenshinRegistrySourceOption(GenshinRegistryType RegistryType, string DisplayName);

    public IReadOnlyList<GenshinRegistrySourceOption> RegistrySourceOptions { get; } =
    [
        new(GenshinRegistryType.Auto, "自动判断"),
        new(GenshinRegistryType.Chinese, "国服"),
        new(GenshinRegistryType.Global, "国际服")
    ];

    [ObservableProperty]
    private GenshinRegistrySourceOption _selectedRegistrySource;

    [ObservableProperty]
    private ObservableCollection<KeyBindingSettingModel> _keyBindingSettingModels = [];

    /// <summary>
    /// 手柄配置
    /// </summary>
    private readonly GamepadConfig _gamepadConfig;

    /// <summary>
    /// 手柄配置，供界面绑定
    /// </summary>
    public GamepadConfig GamepadConfig => _gamepadConfig;

    /// <summary>
    /// 手柄按键可选项
    /// </summary>
    public IReadOnlyList<GamepadButton> GamepadButtons { get; } = Enum.GetValues<GamepadButton>();

    /// <summary>
    /// 右摇杆方向可选项（快捷轮盘）
    /// </summary>
    public IReadOnlyList<GamepadStickDirection> GamepadDirections { get; } = Enum.GetValues<GamepadStickDirection>();

    /// <summary>
    /// 短按/长按可选项
    /// </summary>
    public IReadOnlyList<GamepadPressMode> GamepadPressModes { get; } = Enum.GetValues<GamepadPressMode>();

    [ObservableProperty]
    private ObservableCollection<GamepadBindingSettingModel> _gamepadBindingModels = [];

    /// <summary>
    /// 快捷轮盘绑定（按住修饰键 + 右摇杆方向）
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<GamepadWheelBindingSettingModel> _gamepadWheelBindings = [];

    /// <summary>
    /// 双键组合绑定（修饰键 + 主键，均可短按/长按）
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<GamepadComboBindingSettingModel> _gamepadComboBindings = [];

    /// <summary>
    /// 固定摇杆方向项（地图光标/角色移动/视角，不可修改摇杆本身）
    /// </summary>
    public IReadOnlyList<GamepadFixedInputSettingModel> GamepadFixedInputs { get; } =
    [
        new("地图光标↑", "左摇杆（固定）", false, 0, 1),
        new("地图光标↓", "左摇杆（固定）", false, 0, -1),
        new("地图光标←", "左摇杆（固定）", false, -1, 0),
        new("地图光标→", "左摇杆（固定）", false, 1, 0),
        new("角色移动↑", "左摇杆（固定）", false, 0, 1),
        new("角色移动↓", "左摇杆（固定）", false, 0, -1),
        new("角色移动←", "左摇杆（固定）", false, -1, 0),
        new("角色移动→", "左摇杆（固定）", false, 1, 0),
        new("视角↑", "右摇杆（固定）", true, 0, 1),
        new("视角↓", "右摇杆（固定）", true, 0, -1),
        new("视角←", "右摇杆（固定）", true, -1, 0),
        new("视角→", "右摇杆（固定）", true, 1, 0),
    ];

    /// <summary>
    /// 手柄状态提示文本
    /// </summary>
    [ObservableProperty]
    private string _gamepadStatus = string.Empty;


    public KeyBindingsSettingsPageViewModel(IConfigService configService, ILogger<KeyBindingsSettingsPageViewModel> logger)
    {
        _logger = logger;
        _configService = configService;
        _selectedRegistrySource = RegistrySourceOptions[0];

        // 获取本模块的配置文件
        var config = configService.Get();
        _config = config.KeyBindingsConfig;
        _genshinStartConfig = config.GenshinStartConfig;
        _gamepadConfig = config.GamepadConfig;

        // 开关变化时立即刷新状态提示
        _gamepadConfig.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GamepadConfig.Enabled))
            {
                UpdateGamepadStatus();
            }
        };

        BuildKeyBindingsList();
        BuildGamepadBindingList();
        BuildGamepadWheelList();
        BuildGamepadComboList();

        var list = GetAllNonDirectoryKeyBinding(KeyBindingSettingModels);
        foreach (var keyConfig in list)
        {
            keyConfig.PropertyChanged += (sender, e) =>
            {
                if (sender is KeyBindingSettingModel model)
                {
                    // 使用反射更新配置文件
                    if (e.PropertyName == nameof(model.KeyValue))
                    {
                        Debug.WriteLine($"按键绑定 \"{model.ActionName}\" 变更为 {model.KeyValue}");

                        var pi = _config.GetType().GetProperty(model.ConfigPropertyName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (pi != null && pi.CanWrite)
                        {
                            pi.SetValue(_config, model.KeyValue, null);
                        }
                    }
                }
            };
        }

        foreach (var gamepadModel in GamepadBindingModels)
        {
            gamepadModel.PropertyChanged += (sender, e) =>
            {
                if (sender is GamepadBindingSettingModel model && e.PropertyName == nameof(model.ButtonValue))
                {
                    var pi = _gamepadConfig.GetType().GetProperty(model.ConfigPropertyName,
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (pi != null && pi.CanWrite)
                    {
                        pi.SetValue(_gamepadConfig, model.ButtonValue, null);
                    }
                }
            };
        }

        foreach (var wheelModel in GamepadWheelBindings)
        {
            wheelModel.PropertyChanged += (sender, e) =>
            {
                if (sender is not GamepadWheelBindingSettingModel model)
                {
                    return;
                }

                var propertyName = e.PropertyName == nameof(model.Modifier)
                    ? model.ModifierPropertyName
                    : e.PropertyName == nameof(model.Direction)
                        ? model.DirectionPropertyName
                        : null;
                if (propertyName is null)
                {
                    return;
                }

                var pi = _gamepadConfig.GetType().GetProperty(propertyName,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (pi == null || !pi.CanWrite)
                {
                    return;
                }

                pi.SetValue(_gamepadConfig, e.PropertyName == nameof(model.Modifier) ? model.Modifier : model.Direction, null);
            };
        }
        foreach (var comboModel in GamepadComboBindings)
        {
            comboModel.PropertyChanged += (sender, e) =>
            {
                if (sender is not GamepadComboBindingSettingModel model)
                {
                    return;
                }

                var propertyName = e.PropertyName switch
                {
                    nameof(model.Modifier) => model.ModifierPropertyName,
                    nameof(model.Button) => model.ButtonPropertyName,
                    nameof(model.ModifierMode) => model.ModifierModePropertyName,
                    nameof(model.ButtonMode) => model.ButtonModePropertyName,
                    _ => null,
                };
                if (propertyName is null)
                {
                    return;
                }

                object value = e.PropertyName switch
                {
                    nameof(model.Modifier) => model.Modifier,
                    nameof(model.Button) => model.Button,
                    nameof(model.ModifierMode) => model.ModifierMode,
                    _ => model.ButtonMode,
                };

                var pi = _gamepadConfig.GetType().GetProperty(propertyName,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (pi is { CanWrite: true })
                {
                    pi.SetValue(_gamepadConfig, value, null);
                }
            };
        }
    }

    /// <summary>
    /// 构造手柄按键绑定列表
    /// </summary>
    private void BuildGamepadBindingList()
    {
        GamepadBindingModels =
        [
            new("确认（对话继续/菜单确认）", nameof(_gamepadConfig.Confirm), _gamepadConfig.Confirm),
            new("取消/返回", nameof(_gamepadConfig.Cancel), _gamepadConfig.Cancel),
            new("跳过/推进对话", nameof(_gamepadConfig.SkipDialog), _gamepadConfig.SkipDialog),
            new("拾取/交互", nameof(_gamepadConfig.PickUpOrInteract), _gamepadConfig.PickUpOrInteract),
            new("普通攻击", nameof(_gamepadConfig.NormalAttack), _gamepadConfig.NormalAttack),
            new("元素战技", nameof(_gamepadConfig.ElementalSkill), _gamepadConfig.ElementalSkill),
            new("元素爆发", nameof(_gamepadConfig.ElementalBurst), _gamepadConfig.ElementalBurst),
            new("跳跃", nameof(_gamepadConfig.Jump), _gamepadConfig.Jump),
            new("冲刺", nameof(_gamepadConfig.Sprint), _gamepadConfig.Sprint),
            new("切换瞄准模式", nameof(_gamepadConfig.SwitchAimingMode), _gamepadConfig.SwitchAimingMode),
            new("切换走/跑", nameof(_gamepadConfig.SwitchToWalkOrRun), _gamepadConfig.SwitchToWalkOrRun),
            new("落下（滑翔/攀爬/下落攻击）", nameof(_gamepadConfig.Drop), _gamepadConfig.Drop),
            new("切换小队角色1", nameof(_gamepadConfig.SwitchMember1), _gamepadConfig.SwitchMember1),
            new("切换小队角色2", nameof(_gamepadConfig.SwitchMember2), _gamepadConfig.SwitchMember2),
            new("切换小队角色3", nameof(_gamepadConfig.SwitchMember3), _gamepadConfig.SwitchMember3),
            new("切换小队角色4", nameof(_gamepadConfig.SwitchMember4), _gamepadConfig.SwitchMember4),
            new("呼出快捷轮盘", nameof(_gamepadConfig.ShortcutWheel), _gamepadConfig.ShortcutWheel),
            new("视角回正（鼠标中键）", nameof(_gamepadConfig.CameraRecenter), _gamepadConfig.CameraRecenter),
            new("地图放大", nameof(_gamepadConfig.MapZoomIn), _gamepadConfig.MapZoomIn),
            new("地图缩小", nameof(_gamepadConfig.MapZoomOut), _gamepadConfig.MapZoomOut),
            new("打开队伍配置界面", nameof(_gamepadConfig.OpenPartySetupScreen), _gamepadConfig.OpenPartySetupScreen),
            new("打开好友界面", nameof(_gamepadConfig.OpenFriendsScreen), _gamepadConfig.OpenFriendsScreen),
            new("开启任务追踪", nameof(_gamepadConfig.QuestNavigation), _gamepadConfig.QuestNavigation),
            new("打开派蒙菜单", nameof(_gamepadConfig.OpenPaimonMenu), _gamepadConfig.OpenPaimonMenu),
            new("打开好友聊天（View）", nameof(_gamepadConfig.OpenChatScreen), _gamepadConfig.OpenChatScreen),
        ];
    }

    /// <summary>
    /// 构造快捷轮盘绑定列表（按住 LB + 右摇杆方向）
    /// </summary>
    private void BuildGamepadWheelList()
    {
        GamepadWheelBindings =
        [
            new("打开地图", nameof(_gamepadConfig.OpenMapWheelModifier), nameof(_gamepadConfig.OpenMapWheelDirection),
                _gamepadConfig.OpenMapWheelModifier, _gamepadConfig.OpenMapWheelDirection),
            new("打开背包", nameof(_gamepadConfig.OpenInventoryWheelModifier), nameof(_gamepadConfig.OpenInventoryWheelDirection),
                _gamepadConfig.OpenInventoryWheelModifier, _gamepadConfig.OpenInventoryWheelDirection),
            new("打开任务菜单", nameof(_gamepadConfig.OpenQuestMenuWheelModifier), nameof(_gamepadConfig.OpenQuestMenuWheelDirection),
                _gamepadConfig.OpenQuestMenuWheelModifier, _gamepadConfig.OpenQuestMenuWheelDirection),
            new("打开角色界面", nameof(_gamepadConfig.OpenCharacterScreenWheelModifier), nameof(_gamepadConfig.OpenCharacterScreenWheelDirection),
                _gamepadConfig.OpenCharacterScreenWheelModifier, _gamepadConfig.OpenCharacterScreenWheelDirection),
            new("打开纪行界面", nameof(_gamepadConfig.OpenBattlePassScreenWheelModifier), nameof(_gamepadConfig.OpenBattlePassScreenWheelDirection),
                _gamepadConfig.OpenBattlePassScreenWheelModifier, _gamepadConfig.OpenBattlePassScreenWheelDirection),
            new("打开活动面板", nameof(_gamepadConfig.OpenTheEventsMenuWheelModifier), nameof(_gamepadConfig.OpenTheEventsMenuWheelDirection),
                _gamepadConfig.OpenTheEventsMenuWheelModifier, _gamepadConfig.OpenTheEventsMenuWheelDirection),
            new("打开冒险之证", nameof(_gamepadConfig.OpenAdventurerHandbookWheelModifier), nameof(_gamepadConfig.OpenAdventurerHandbookWheelDirection),
                _gamepadConfig.OpenAdventurerHandbookWheelModifier, _gamepadConfig.OpenAdventurerHandbookWheelDirection),
            new("打开祈愿界面", nameof(_gamepadConfig.OpenWishScreenWheelModifier), nameof(_gamepadConfig.OpenWishScreenWheelDirection),
                _gamepadConfig.OpenWishScreenWheelModifier, _gamepadConfig.OpenWishScreenWheelDirection),
        ];
    }

    /// <summary>
    /// 构造双键组合列表（修饰键 + 主键，两个键均可短按/长按）
    /// </summary>
    private void BuildGamepadComboList()
    {
        GamepadComboBindings =
        [
            new("切换小队角色5", nameof(_gamepadConfig.SwitchMember5Modifier), nameof(_gamepadConfig.SwitchMember5),
                nameof(_gamepadConfig.SwitchMember5ModifierPressMode), nameof(_gamepadConfig.SwitchMember5PressMode),
                _gamepadConfig.SwitchMember5Modifier, _gamepadConfig.SwitchMember5,
                _gamepadConfig.SwitchMember5ModifierPressMode, _gamepadConfig.SwitchMember5PressMode),
            new("特定玩法内交互（T）", nameof(_gamepadConfig.InteractionInSomeModeModifier), nameof(_gamepadConfig.InteractionInSomeMode),
                nameof(_gamepadConfig.InteractionInSomeModeModifierPressMode), nameof(_gamepadConfig.InteractionInSomeModePressMode),
                _gamepadConfig.InteractionInSomeModeModifier, _gamepadConfig.InteractionInSomeMode,
                _gamepadConfig.InteractionInSomeModeModifierPressMode, _gamepadConfig.InteractionInSomeModePressMode),
            new("快捷使用小道具", nameof(_gamepadConfig.QuickUseGadgetModifier), nameof(_gamepadConfig.QuickUseGadget),
                nameof(_gamepadConfig.QuickUseGadgetModifierPressMode), nameof(_gamepadConfig.QuickUseGadgetPressMode),
                _gamepadConfig.QuickUseGadgetModifier, _gamepadConfig.QuickUseGadget,
                _gamepadConfig.QuickUseGadgetModifierPressMode, _gamepadConfig.QuickUseGadgetPressMode),
            new("中断挑战", nameof(_gamepadConfig.AbandonChallengeModifier), nameof(_gamepadConfig.AbandonChallenge),
                nameof(_gamepadConfig.AbandonChallengeModifierPressMode), nameof(_gamepadConfig.AbandonChallengePressMode),
                _gamepadConfig.AbandonChallengeModifier, _gamepadConfig.AbandonChallenge,
                _gamepadConfig.AbandonChallengeModifierPressMode, _gamepadConfig.AbandonChallengePressMode),
            new("打开多人游戏界面", nameof(_gamepadConfig.OpenCoOpScreenModifier), nameof(_gamepadConfig.OpenCoOpScreen),
                nameof(_gamepadConfig.OpenCoOpScreenModifierPressMode), nameof(_gamepadConfig.OpenCoOpScreenPressMode),
                _gamepadConfig.OpenCoOpScreenModifier, _gamepadConfig.OpenCoOpScreen,
                _gamepadConfig.OpenCoOpScreenModifierPressMode, _gamepadConfig.OpenCoOpScreenPressMode),
            new("查看教程详情", nameof(_gamepadConfig.CheckTutorialDetailsModifier), nameof(_gamepadConfig.CheckTutorialDetails),
                nameof(_gamepadConfig.CheckTutorialDetailsModifierPressMode), nameof(_gamepadConfig.CheckTutorialDetailsPressMode),
                _gamepadConfig.CheckTutorialDetailsModifier, _gamepadConfig.CheckTutorialDetails,
                _gamepadConfig.CheckTutorialDetailsModifierPressMode, _gamepadConfig.CheckTutorialDetailsPressMode),
            new("元素视野", nameof(_gamepadConfig.ElementalSightModifier), nameof(_gamepadConfig.ElementalSight),
                nameof(_gamepadConfig.ElementalSightModifierPressMode), nameof(_gamepadConfig.ElementalSightPressMode),
                _gamepadConfig.ElementalSightModifier, _gamepadConfig.ElementalSight,
                _gamepadConfig.ElementalSightModifierPressMode, _gamepadConfig.ElementalSightPressMode),
            new("镜头拉近", nameof(_gamepadConfig.CameraZoomInModifier), nameof(_gamepadConfig.CameraZoomIn),
                nameof(_gamepadConfig.CameraZoomInModifierPressMode), nameof(_gamepadConfig.CameraZoomInPressMode),
                _gamepadConfig.CameraZoomInModifier, _gamepadConfig.CameraZoomIn,
                _gamepadConfig.CameraZoomInModifierPressMode, _gamepadConfig.CameraZoomInPressMode),
            new("镜头拉远", nameof(_gamepadConfig.CameraZoomOutModifier), nameof(_gamepadConfig.CameraZoomOut),
                nameof(_gamepadConfig.CameraZoomOutModifierPressMode), nameof(_gamepadConfig.CameraZoomOutPressMode),
                _gamepadConfig.CameraZoomOutModifier, _gamepadConfig.CameraZoomOut,
                _gamepadConfig.CameraZoomOutModifierPressMode, _gamepadConfig.CameraZoomOutPressMode),
        ];
    }

    /// <summary>
    /// 右摇杆单次转动测试：用于验证白色扇形检测是否跟随视角变化。
    /// </summary>
    [RelayCommand]
    private void TestGamepadTurn90() => TestGamepadTurn(90);

    [RelayCommand]
    private void TestGamepadTurn60() => TestGamepadTurn(60);

    [RelayCommand]
    private void TestGamepadTurn30() => TestGamepadTurn(30);

    /// <summary>
    /// 右摇杆最大推送 300ms，标定每毫秒转动角度。
    /// </summary>
    [RelayCommand]
    private void TestGamepadTurnRate() => TestGamepadTurnDuration(300);

    /// <summary>
    /// 右摇杆最大推 Turn180DurationMs 毫秒，视为转动 180 度，保存每度毫秒数。
    /// </summary>
    [RelayCommand]
    private void CalibrateGamepadTurn180()
    {
        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        var durationMs = (int)Math.Clamp(_gamepadConfig.Turn180DurationMs, 100, 10000);
        var ok = GamepadInputBackend.TestTurnDuration(durationMs, out var error);
        if (!ok)
        {
            GamepadStatus = $"标定失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
            return;
        }

        _gamepadConfig.TurnMillisecondsPerDegree = durationMs / 180.0;
        _configService.Save();
        GamepadStatus =
            $"180° 标定：最大推 {durationMs}ms，已写入 TurnMillisecondsPerDegree={durationMs / 180.0:F2}ms/°";
        _logger.LogInformation(
            "手柄转向 180° 标定：最大推 {Duration}ms，已保存 TurnMillisecondsPerDegree={MsPerDegree:F3}",
            durationMs, durationMs / 180.0);
    }

    private void TestGamepadTurn(int degrees)
    {
        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        double? before = null;
        try
        {
            using var ra = GameTask.Common.TaskControl.CaptureToRectArea();
            before = GameTask.Common.Map.CameraOrientation.Compute(ra.SrcMat);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "测试右摇杆前识别朝向失败");
        }

        var ok = GamepadInputBackend.TestTurn(
            degrees, _gamepadConfig.TurnMillisecondsPerDegree, out var durationMs, out var error);
        if (!ok)
        {
            GamepadStatus = $"测试失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
            return;
        }

        double? after = null;
        try
        {
            using var ra = GameTask.Common.TaskControl.CaptureToRectArea();
            after = GameTask.Common.Map.CameraOrientation.Compute(ra.SrcMat);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "测试右摇杆后识别朝向失败");
        }

        if (before is not null && after is not null)
        {
            var delta = NormalizeAngleDelta(after.Value - before.Value);
            var rate = Math.Abs(delta) / Math.Max(durationMs, 1);
            GamepadStatus =
                $"右摇杆 {degrees}°（最大推）：前 {before:F1}° → 后 {after:F1}°，变化 {delta:F1}°，时长 {durationMs}ms，速率 {rate:F3}°/ms（{1 / Math.Max(rate, 1e-6):F2}ms/°）";
            _logger.LogInformation(
                "手柄转向标定：角度 {Degrees}°，前 {Before:F1}°，后 {After:F1}°，变化 {Delta:F1}°，时长 {Duration}ms，速率 {Rate:F4}°/ms",
                degrees, before, after, delta, durationMs, rate);
        }
        else
        {
            GamepadStatus = $"已发送右摇杆 {degrees}° 测试";
        }
    }

    private void TestGamepadTurnDuration(int durationMs)
    {
        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        double? before = null;
        try
        {
            using var ra = GameTask.Common.TaskControl.CaptureToRectArea();
            before = GameTask.Common.Map.CameraOrientation.Compute(ra.SrcMat);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "标定右摇杆前识别朝向失败");
        }

        var ok = GamepadInputBackend.TestTurnDuration(durationMs, out var error);
        if (!ok)
        {
            GamepadStatus = $"标定失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
            return;
        }

        double? after = null;
        try
        {
            using var ra = GameTask.Common.TaskControl.CaptureToRectArea();
            after = GameTask.Common.Map.CameraOrientation.Compute(ra.SrcMat);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "标定右摇杆后识别朝向失败");
        }

        if (before is not null && after is not null)
        {
            var delta = NormalizeAngleDelta(after.Value - before.Value);
            var rate = Math.Abs(delta) / Math.Max(durationMs, 1);
            if (Math.Abs(delta) < 1 || rate <= 0)
            {
                GamepadStatus = $"最大推 {durationMs}ms 角度变化过小（{delta:F1}°），未写入配置";
                return;
            }

            var msPerDegree = Math.Clamp(1 / rate, 0.1, 100);
            _gamepadConfig.TurnMillisecondsPerDegree = msPerDegree;
            _configService.Save();
            GamepadStatus =
                $"最大推 {durationMs}ms：前 {before:F1}° → 后 {after:F1}°，变化 {delta:F1}°，速率 {rate:F3}°/ms，已写入 {msPerDegree:F2}ms/°";
            _logger.LogInformation(
                "手柄转向标定：最大推 {Duration}ms，前 {Before:F1}°，后 {After:F1}°，变化 {Delta:F1}°，速率 {Rate:F4}°/ms，已保存 TurnMillisecondsPerDegree={MsPerDegree:F2}",
                durationMs, before, after, delta, rate, msPerDegree);
        }
        else
        {
            GamepadStatus = $"已发送最大推 {durationMs}ms 标定";
        }
    }

    private static double NormalizeAngleDelta(double delta)
    {
        delta %= 360.0;
        if (delta > 180.0)
        {
            delta -= 360.0;
        }
        else if (delta < -180.0)
        {
            delta += 360.0;
        }

        return delta;
    }

    /// <summary>
    /// 测试确认键，便于确认虚拟手柄可用
    /// </summary>
    [RelayCommand]
    private void TestGamepadConfirm()
    {
        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        var button = _gamepadConfig.Confirm;
        if (GamepadInputBackend.TestButton(button, _gamepadConfig.PressDurationMs, out var error))
        {
            GamepadStatus = $"已发送按键：{button}";
        }
        else
        {
            GamepadStatus = $"发送失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
        }
    }

    /// <summary>
    /// 单行绑定测试：临时连接虚拟手柄按一次当前行的按键
    /// </summary>
    [RelayCommand]
    private void TestGamepadBinding(GamepadBindingSettingModel? model)
    {
        if (model is null)
        {
            return;
        }

        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        var duration = GetGamepadTestDuration(model.ConfigPropertyName);
        var (modifier, button) = ResolveGamepadTestCombo(model.ConfigPropertyName, model.ButtonValue);
        var (modifierMode, _) = ResolvePressModes(model.ConfigPropertyName);
        var modifierHoldMs = modifierMode == GamepadPressMode.Long ? _gamepadConfig.LongPressDurationMs : 30;
        var success = modifier != GamepadButton.None
            ? GamepadInputBackend.TestCombo(modifier, button, duration, out var error, modifierHoldMs)
            : GamepadInputBackend.TestButton(button, duration, out error);
        if (success)
        {
            GamepadStatus = modifier != GamepadButton.None
                ? $"已测试组合键：{model.ActionName} → {modifier}+{button}"
                : $"已测试：{model.ActionName} → {button}";
        }
        else
        {
            GamepadStatus = $"测试失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
        }
    }

    /// <summary>
    /// 双键组合行测试：按行内配置的短按/长按方式执行
    /// </summary>
    [RelayCommand]
    private void TestGamepadComboBinding(GamepadComboBindingSettingModel? model)
    {
        if (model is null)
        {
            return;
        }

        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        var pressDuration = model.ButtonMode == GamepadPressMode.Long
            ? _gamepadConfig.LongPressDurationMs
            : Math.Max(120, _gamepadConfig.PressDurationMs);
        var modifierHold = model.ModifierMode == GamepadPressMode.Long
            ? _gamepadConfig.LongPressDurationMs
            : 30;

        if (GamepadInputBackend.TestCombo(model.Modifier, model.Button, pressDuration, out var error, modifierHold))
        {
            GamepadStatus = $"已测试组合键：{model.ActionName} → {model.Modifier}({model.ModifierMode})+{model.Button}({model.ButtonMode})";
        }
        else
        {
            GamepadStatus = $"测试失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
        }
    }

    /// <summary>
    /// 固定摇杆测试：左摇杆前进 / 右摇杆向右转视角
    /// </summary>
    [RelayCommand]
    private void TestGamepadFixedInput(GamepadFixedInputSettingModel? model)
    {
        if (model is null)
        {
            return;
        }

        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        var ok = GamepadInputBackend.TestStick(model.IsRightStick, model.X, model.Y, 600, out var error);

        GamepadStatus = ok
            ? $"已测试固定摇杆：{model.ActionName} → {model.ValueText}"
            : $"测试失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
    }

    private int GetGamepadTestDuration(string propertyName)
    {
        // 瞄准模式（LT）需要长按才能触发，其他按键保持较短时间
        if (propertyName == nameof(GamepadConfig.SwitchAimingMode)
            || propertyName == nameof(GamepadConfig.ShortcutWheel))
        {
            return 800;
        }

        var (_, buttonMode) = ResolvePressModes(propertyName);
        return buttonMode == GamepadPressMode.Long
            ? _gamepadConfig.LongPressDurationMs
            : Math.Max(120, _gamepadConfig.PressDurationMs);
    }

    private (GamepadPressMode Modifier, GamepadPressMode Button) ResolvePressModes(string propertyName)
    {
        return propertyName switch
        {
            nameof(GamepadConfig.SwitchMember5) or nameof(GamepadConfig.SwitchMember5Modifier)
                => (_gamepadConfig.SwitchMember5ModifierPressMode, _gamepadConfig.SwitchMember5PressMode),
            nameof(GamepadConfig.QuickUseGadget) or nameof(GamepadConfig.QuickUseGadgetModifier)
                => (_gamepadConfig.QuickUseGadgetModifierPressMode, _gamepadConfig.QuickUseGadgetPressMode),
            nameof(GamepadConfig.ElementalSight) or nameof(GamepadConfig.ElementalSightModifier)
                => (_gamepadConfig.ElementalSightModifierPressMode, _gamepadConfig.ElementalSightPressMode),
            nameof(GamepadConfig.InteractionInSomeMode) or nameof(GamepadConfig.InteractionInSomeModeModifier)
                => (_gamepadConfig.InteractionInSomeModeModifierPressMode, _gamepadConfig.InteractionInSomeModePressMode),
            nameof(GamepadConfig.AbandonChallenge) or nameof(GamepadConfig.AbandonChallengeModifier)
                => (_gamepadConfig.AbandonChallengeModifierPressMode, _gamepadConfig.AbandonChallengePressMode),
            nameof(GamepadConfig.OpenCoOpScreen) or nameof(GamepadConfig.OpenCoOpScreenModifier)
                => (_gamepadConfig.OpenCoOpScreenModifierPressMode, _gamepadConfig.OpenCoOpScreenPressMode),
            nameof(GamepadConfig.CheckTutorialDetails) or nameof(GamepadConfig.CheckTutorialDetailsModifier)
                => (_gamepadConfig.CheckTutorialDetailsModifierPressMode, _gamepadConfig.CheckTutorialDetailsPressMode),
            nameof(GamepadConfig.CameraZoomIn) or nameof(GamepadConfig.CameraZoomInModifier)
                => (_gamepadConfig.CameraZoomInModifierPressMode, _gamepadConfig.CameraZoomInPressMode),
            nameof(GamepadConfig.CameraZoomOut) or nameof(GamepadConfig.CameraZoomOutModifier)
                => (_gamepadConfig.CameraZoomOutModifierPressMode, _gamepadConfig.CameraZoomOutPressMode),
            _ => (GamepadPressMode.Short, GamepadPressMode.Short),
        };
    }

    private static bool IsCameraZoomProperty(string propertyName)
    {
        return propertyName is nameof(GamepadConfig.CameraZoomIn) or nameof(GamepadConfig.CameraZoomInModifier)
            or nameof(GamepadConfig.CameraZoomOut) or nameof(GamepadConfig.CameraZoomOutModifier);
    }

    private (GamepadButton Modifier, GamepadButton Button) ResolveGamepadTestCombo(string propertyName, GamepadButton value)
    {
        return propertyName switch
        {
            nameof(GamepadConfig.SwitchMember5) => (_gamepadConfig.SwitchMember5Modifier, value),
            nameof(GamepadConfig.SwitchMember5Modifier) => (value, _gamepadConfig.SwitchMember5),
            nameof(GamepadConfig.QuickUseGadget) => (_gamepadConfig.QuickUseGadgetModifier, value),
            nameof(GamepadConfig.QuickUseGadgetModifier) => (value, _gamepadConfig.QuickUseGadget),
            nameof(GamepadConfig.ElementalSight) => (_gamepadConfig.ElementalSightModifier, value),
            nameof(GamepadConfig.ElementalSightModifier) => (value, _gamepadConfig.ElementalSight),
            nameof(GamepadConfig.InteractionInSomeMode) => (_gamepadConfig.InteractionInSomeModeModifier, value),
            nameof(GamepadConfig.InteractionInSomeModeModifier) => (value, _gamepadConfig.InteractionInSomeMode),
            nameof(GamepadConfig.AbandonChallenge) => (_gamepadConfig.AbandonChallengeModifier, value),
            nameof(GamepadConfig.AbandonChallengeModifier) => (value, _gamepadConfig.AbandonChallenge),
            nameof(GamepadConfig.OpenCoOpScreen) => (_gamepadConfig.OpenCoOpScreenModifier, value),
            nameof(GamepadConfig.OpenCoOpScreenModifier) => (value, _gamepadConfig.OpenCoOpScreen),
            nameof(GamepadConfig.CheckTutorialDetails) => (_gamepadConfig.CheckTutorialDetailsModifier, value),
            nameof(GamepadConfig.CheckTutorialDetailsModifier) => (value, _gamepadConfig.CheckTutorialDetails),
            nameof(GamepadConfig.CameraZoomIn) => (_gamepadConfig.CameraZoomInModifier, value),
            nameof(GamepadConfig.CameraZoomInModifier) => (value, _gamepadConfig.CameraZoomIn),
            nameof(GamepadConfig.CameraZoomOut) => (_gamepadConfig.CameraZoomOutModifier, value),
            nameof(GamepadConfig.CameraZoomOutModifier) => (value, _gamepadConfig.CameraZoomOut),
            _ => (GamepadButton.None, value),
        };
    }

    /// <summary>
    /// 快捷轮盘行测试：按住修饰键 + 右摇杆方向
    /// </summary>
    [RelayCommand]
    private void TestGamepadWheelBinding(GamepadWheelBindingSettingModel? model)
    {
        if (model is null)
        {
            return;
        }

        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "请先启用手柄模式";
            return;
        }

        if (GamepadInputBackend.TestWheel(model.Modifier, model.Direction, Math.Max(250, _gamepadConfig.WheelSelectionHoldMs), out var error))
        {
            GamepadStatus = $"已测试轮盘：{model.ActionName} → {model.Modifier}+{model.Direction}";
        }
        else
        {
            GamepadStatus = $"测试失败：{error ?? "虚拟手柄未连接，请确认已安装 ViGEmBus 驱动"}";
        }
    }

    /// <summary>
    /// 恢复默认手柄按键
    /// </summary>
    [RelayCommand]
    private void ResetGamepadBindings()
    {
        var defaults = new GamepadConfig();
        foreach (var pi in typeof(GamepadConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if ((pi.PropertyType == typeof(GamepadButton) || pi.PropertyType == typeof(GamepadStickDirection)
                 || pi.PropertyType == typeof(GamepadPressMode)) && pi.CanWrite)
            {
                pi.SetValue(_gamepadConfig, pi.GetValue(defaults));
            }
        }

        foreach (var model in GamepadBindingModels)
        {
            var pi = typeof(GamepadConfig).GetProperty(model.ConfigPropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (pi?.GetValue(_gamepadConfig) is GamepadButton button)
            {
                model.ButtonValue = button;
            }
        }

        foreach (var model in GamepadWheelBindings)
        {
            var modifierPi = typeof(GamepadConfig).GetProperty(model.ModifierPropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var directionPi = typeof(GamepadConfig).GetProperty(model.DirectionPropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            if (modifierPi?.GetValue(_gamepadConfig) is GamepadButton modifier)
            {
                model.Modifier = modifier;
            }

            if (directionPi?.GetValue(_gamepadConfig) is GamepadStickDirection direction)
            {
                model.Direction = direction;
            }
        }

        foreach (var model in GamepadComboBindings)
        {
            var modifierPi = typeof(GamepadConfig).GetProperty(model.ModifierPropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var buttonPi = typeof(GamepadConfig).GetProperty(model.ButtonPropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var modifierModePi = typeof(GamepadConfig).GetProperty(model.ModifierModePropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var buttonModePi = typeof(GamepadConfig).GetProperty(model.ButtonModePropertyName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            if (modifierPi?.GetValue(_gamepadConfig) is GamepadButton modifier)
            {
                model.Modifier = modifier;
            }

            if (buttonPi?.GetValue(_gamepadConfig) is GamepadButton button)
            {
                model.Button = button;
            }

            if (modifierModePi?.GetValue(_gamepadConfig) is GamepadPressMode modifierMode)
            {
                model.ModifierMode = modifierMode;
            }

            if (buttonModePi?.GetValue(_gamepadConfig) is GamepadPressMode buttonMode)
            {
                model.ButtonMode = buttonMode;
            }
        }

        GamepadStatus = "已恢复默认按键";
    }


    /// <inheritdoc />
    public override void OnNavigatedTo()
    {
        UpdateGamepadStatus();
    }

    private void UpdateGamepadStatus()
    {
        if (!_gamepadConfig.Enabled)
        {
            GamepadStatus = "手柄模式未启用";
            return;
        }

        GamepadStatus = "手柄模式已启用：开始任务后连接虚拟手柄（需游戏内同时切到手柄控制）";
    }


    public static List<KeyBindingSettingModel> GetAllNonDirectoryKeyBinding(IEnumerable<KeyBindingSettingModel> modelList)
    {
        var list = new List<KeyBindingSettingModel>();
        foreach (var keyBindingSettingModel in modelList)
        {
            if (!keyBindingSettingModel.IsDirectory)
            {
                list.Add(keyBindingSettingModel);
            }

            list.AddRange(GetAllNonDirectoryChildren(keyBindingSettingModel));
        }

        return list;
    }

    public static List<KeyBindingSettingModel> GetAllNonDirectoryChildren(KeyBindingSettingModel model)
    {
        var result = new List<KeyBindingSettingModel>();

        if (model.Children.Count == 0)
        {
            return result;
        }

        foreach (var child in model.Children)
        {
            if (!child.IsDirectory)
            {
                result.Add(child);
            }

            // 递归调用以获取子节点中的非目录对象
            result.AddRange(GetAllNonDirectoryChildren(child));
        }

        return result;
    }

    /// <summary>
    /// 构造按键绑定列表
    /// </summary>
    private void BuildKeyBindingsList()
    {
        // 动作按键
        var actionDirectory = new KeyBindingSettingModel("动作");

        // 菜单按键
        var menuDirectory = new KeyBindingSettingModel("菜单");

        // 添加动作按键的二级菜单
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "向前移动",
                    nameof(_config.MoveForward),
                    _config.MoveForward
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "向后移动",
                    nameof(_config.MoveBackward),
                    _config.MoveBackward
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "向左移动",
                    nameof(_config.MoveLeft),
                    _config.MoveLeft
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "向右移动",
                    nameof(_config.MoveRight),
                    _config.MoveRight
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换走/跑；特定操作模式下向下移动",
                    nameof(_config.SwitchToWalkOrRun),
                    _config.SwitchToWalkOrRun
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "普通攻击",
                    nameof(_config.NormalAttack),
                    _config.NormalAttack
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "元素战技",
                    nameof(_config.ElementalSkill),
                    _config.ElementalSkill
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "元素爆发",
                    nameof(_config.ElementalBurst),
                    _config.ElementalBurst
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "冲刺（键盘）",
                    nameof(_config.SprintKeyboard),
                    _config.SprintKeyboard
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "冲刺（鼠标）",
                    nameof(_config.SprintMouse),
                    _config.SprintMouse
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换瞄准模式",
                    nameof(_config.SwitchAimingMode),
                    _config.SwitchAimingMode
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "跳跃；特定操作模式下向上移动",
                    nameof(_config.Jump),
                    _config.Jump
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "落下",
                    nameof(_config.Drop),
                    _config.Drop
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "拾取/交互（自动拾取由AutoPick模块管理）",
                    nameof(_config.PickUpOrInteract),
                    _config.PickUpOrInteract
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "确认（对话继续/菜单确认）",
                    nameof(_config.Confirm),
                    _config.Confirm
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "取消/返回",
                    nameof(_config.Cancel),
                    _config.Cancel
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "跳过/推进对话",
                    nameof(_config.SkipDialog),
                    _config.SkipDialog
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "快捷使用小道具",
                    nameof(_config.QuickUseGadget),
                    _config.QuickUseGadget
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "特定玩法内交互操作",
                    nameof(_config.InteractionInSomeMode),
                    _config.InteractionInSomeMode
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "开启任务追踪",
                    nameof(_config.QuestNavigation),
                    _config.QuestNavigation
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "中断挑战",
                    nameof(_config.AbandonChallenge),
                    _config.AbandonChallenge
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换小队角色1",
                    nameof(_config.SwitchMember1),
                    _config.SwitchMember1
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换小队角色2",
                    nameof(_config.SwitchMember2),
                    _config.SwitchMember2
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换小队角色3",
                    nameof(_config.SwitchMember3),
                    _config.SwitchMember3
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换小队角色4",
                    nameof(_config.SwitchMember4),
                    _config.SwitchMember4
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "切换小队角色5",
                    nameof(_config.SwitchMember5),
                    _config.SwitchMember5
                ));
        actionDirectory.Children.Add(new KeyBindingSettingModel(
                    "呼出快捷轮盘",
                    nameof(_config.ShortcutWheel),
                    _config.ShortcutWheel
                ));

        // 添加菜单按键的二级菜单
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开背包",
                    nameof(_config.OpenInventory),
                    _config.OpenInventory
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开角色界面",
                    nameof(_config.OpenCharacterScreen),
                    _config.OpenCharacterScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开地图",
                    nameof(_config.OpenMap),
                    _config.OpenMap
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开派蒙界面",
                    nameof(_config.OpenPaimonMenu),
                    _config.OpenPaimonMenu
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开冒险之证界面",
                    nameof(_config.OpenAdventurerHandbook),
                    _config.OpenAdventurerHandbook
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开多人游戏界面",
                    nameof(_config.OpenCoOpScreen),
                    _config.OpenCoOpScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开祈愿界面",
                    nameof(_config.OpenWishScreen),
                    _config.OpenWishScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开纪行界面",
                    nameof(_config.OpenBattlePassScreen),
                    _config.OpenBattlePassScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开活动面板",
                    nameof(_config.OpenTheEventsMenu),
                    _config.OpenTheEventsMenu
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开玩法系统界面（尘歌壶内猫尾酒馆内）",
                    nameof(_config.OpenTheSettingsMenu),
                    _config.OpenTheSettingsMenu
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开摆设界面（尘歌壶内）",
                    nameof(_config.OpenTheFurnishingScreen),
                    _config.OpenTheFurnishingScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开星之归还（条件符合期间生效）",
                    nameof(_config.OpenStellarReunion),
                    _config.OpenStellarReunion
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "开关任务菜单",
                    nameof(_config.OpenQuestMenu),
                    _config.OpenQuestMenu
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开通知详情",
                    nameof(_config.OpenNotificationDetails),
                    _config.OpenNotificationDetails
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开聊天界面",
                    nameof(_config.OpenChatScreen),
                    _config.OpenChatScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开特殊环境说明",
                    nameof(_config.OpenSpecialEnvironmentInformation),
                    _config.OpenSpecialEnvironmentInformation
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "查看教程详情",
                    nameof(_config.CheckTutorialDetails),
                    _config.CheckTutorialDetails
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "长按打开元素视野",
                    nameof(_config.ElementalSight),
                    _config.ElementalSight
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "呼出鼠标",
                    nameof(_config.ShowCursor),
                    _config.ShowCursor
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开队伍配置界面",
                    nameof(_config.OpenPartySetupScreen),
                    _config.OpenPartySetupScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "打开好友界面",
                    nameof(_config.OpenFriendsScreen),
                    _config.OpenFriendsScreen
                ));
        menuDirectory.Children.Add(new KeyBindingSettingModel(
                    "隐藏主界面",
                    nameof(_config.HideUI),
                    _config.HideUI
                ));

        KeyBindingSettingModels.Add(actionDirectory);
        KeyBindingSettingModels.Add(menuDirectory);
    }

    /// <summary>
    /// 从注册表中读取按键
    /// </summary>
    [RelayCommand]
    private void FetchFromRegistry()
    {
        // 读取注册表
        SettingsContainer settings = new(SelectedRegistrySource.RegistryType, _genshinStartConfig.InstallPath);
        settings.FromReg();

        var keySetting = settings.OverrideController?.KeyboardMap?.ActionElementMap;
        if (keySetting != null)
        {
            foreach (var item in keySetting)
            {
                if (item.ElementIdentifierId is { } keyId)
                {
                    // 跳过无法识别的按键
                    if (keyId.ToName() == "Unknown" || keyId.ToName() == "None")
                    {
                        continue;
                    }
                    var key = KeyIdConverter.FromVK(keyId.ToVK());
                    switch (item.ActionId)
                    {
                        case ActionId.MoveForwardShow:
                            _config.MoveForward = key;
                            break;
                        case ActionId.MoveBackShow:
                            _config.MoveBackward = key;
                            break;
                        case ActionId.MoveLeftShow:
                            _config.MoveLeft = key;
                            break;
                        case ActionId.MoveRightShow:
                            _config.MoveRight = key;
                            break;
                        case ActionId.WalkRun:
                            _config.SwitchToWalkOrRun = key;
                            break;
                        case ActionId.Attack:
                            _config.NormalAttack = key;
                            break;
                        case ActionId.ElementalSkill:
                            _config.ElementalSkill = key;
                            break;
                        case ActionId.ElementalBurst:
                            _config.ElementalBurst = key;
                            break;
                        case ActionId.Sprint:
                            if (key >= KeyId.MouseLeftButton && key <= KeyId.MouseSideButton2)
                            {
                                _config.SprintMouse = key;
                            }
                            else
                            {
                                _config.SprintKeyboard = key;
                            }
                            break;
                        case ActionId.AimMode:
                            _config.SwitchAimingMode = key;
                            break;
                        case ActionId.Jump:
                            _config.Jump = key;
                            break;
                        case ActionId.CancelClimb:
                            _config.Drop = key;
                            break;
                        // TODO: 拾取&交互可能不正确
                        case ActionId.UseTalk:
                            _config.PickUpOrInteract = key;
                            break;
                        case ActionId.Gadget:
                            _config.QuickUseGadget = key;
                            break;
                        case ActionId.InteractionSomeModes:
                            _config.InteractionInSomeMode = key;
                            break;
                        case ActionId.Navigation:
                            _config.QuestNavigation = key;
                            break;
                        case ActionId.AbandonChallenge:
                            _config.AbandonChallenge = key;
                            break;
                        case ActionId.Char1:
                            _config.SwitchMember1 = key;
                            break;
                        case ActionId.Char2:
                            _config.SwitchMember2 = key;
                            break;
                        case ActionId.Char3:
                            _config.SwitchMember3 = key;
                            break;
                        case ActionId.Char4:
                            _config.SwitchMember4 = key;
                            break;
                        case ActionId.Char5:
                            _config.SwitchMember5 = key;
                            break;
                        case ActionId.QuickWheel:
                            _config.ShortcutWheel = key;
                            break;
                        case ActionId.Inventory:
                            _config.OpenInventory = key;
                            break;
                        case ActionId.CharacterList:
                            _config.OpenCharacterScreen = key;
                            break;
                        case ActionId.Map:
                            _config.OpenMap = key;
                            break;
                        // TODO: 派蒙界面可能不正确
                        case ActionId.MenuGamepad:
                            _config.OpenPaimonMenu = key;
                            break;
                        case ActionId.AdventurerHandbook:
                            _config.OpenAdventurerHandbook = key;
                            break;
                        case ActionId.CoOp:
                            _config.OpenCoOpScreen = key;
                            break;
                        case ActionId.Wish:
                            _config.OpenWishScreen = key;
                            break;
                        case ActionId.BattlePass:
                            _config.OpenBattlePassScreen = key;
                            break;
                        case ActionId.Events:
                            _config.OpenTheEventsMenu = key;
                            break;
                        case ActionId.PotTasks:
                            _config.OpenTheSettingsMenu = key;
                            break;
                        case ActionId.PotEdit:
                            _config.OpenTheFurnishingScreen = key;
                            break;
                        // TODO: 星之归还未找到
                        case ActionId.QuestList:
                            _config.OpenQuestMenu = key;
                            break;
                        case ActionId.NotificationDetails:
                            _config.OpenNotificationDetails = key;
                            break;
                        case ActionId.Chat:
                            _config.OpenChatScreen = key;
                            break;
                        case ActionId.EnvironmentInfo:
                            _config.OpenSpecialEnvironmentInformation = key;
                            break;
                        case ActionId.Tutorial:
                            _config.CheckTutorialDetails = key;
                            break;
                        case ActionId.ElementalSight:
                            _config.ElementalSight = key;
                            break;
                        case ActionId.ShowCursor:
                            _config.ShowCursor = key;
                            break;
                        case ActionId.PartySetup:
                            _config.OpenPartySetupScreen = key;
                            break;
                        case ActionId.Friends:
                            _config.OpenFriendsScreen = key;
                            break;
                         // TODO: 隐藏主界面未找到
                        default:
                            break;
                    }
                }
            }

            // 重新加载按键绑定列表
            KeyBindingSettingModels.Clear();
            BuildKeyBindingsList();
            var list = GetAllNonDirectoryKeyBinding(KeyBindingSettingModels);
            foreach (var keyConfig in list)
            {
                keyConfig.PropertyChanged += (sender, e) =>
                {
                    if (sender is KeyBindingSettingModel model)
                    {
                        // 使用反射更新配置文件
                        if (e.PropertyName == nameof(model.KeyValue))
                        {
                            Debug.WriteLine($"按键绑定 \"{model.ActionName}\" 变更为 {model.KeyValue}");

                            var pi = _config.GetType().GetProperty(model.ConfigPropertyName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            if (pi != null && pi.CanWrite)
                            {
                                pi.SetValue(_config, model.KeyValue, null);
                            }
                        }
                    }
                };
            }
        }
    }
    
    
     /// <summary>
    /// 根据默认键位，将脚本中写死的按键映射为实际的按键
    /// </summary>
    /// <param name="source"></param>
    /// <returns></returns>
    public static VK MappingKey(VK source)
    {
        if (TaskContext.Instance().Config.KeyBindingsConfig.GlobalKeyMappingEnabled)
        {
            // NOTE: 普攻、鼠标的冲刺、元素视野、视角居中和派蒙菜单不支持改键，此处不会进行映射
            return source switch
            {
                VK.VK_W => GIActions.MoveForward.ToActionKey().ToVK(),
                VK.VK_S => GIActions.MoveBackward.ToActionKey().ToVK(),
                VK.VK_A => GIActions.MoveLeft.ToActionKey().ToVK(),
                VK.VK_D => GIActions.MoveRight.ToActionKey().ToVK(),
                VK.VK_LCONTROL => GIActions.SwitchToWalkOrRun.ToActionKey().ToVK(),
                VK.VK_E => GIActions.ElementalSkill.ToActionKey().ToVK(),
                VK.VK_Q => GIActions.ElementalBurst.ToActionKey().ToVK(),
                VK.VK_LSHIFT => GIActions.SprintKeyboard.ToActionKey().ToVK(),
                VK.VK_R => GIActions.SwitchAimingMode.ToActionKey().ToVK(),
                VK.VK_SPACE => GIActions.Jump.ToActionKey().ToVK(),
                VK.VK_X => GIActions.Drop.ToActionKey().ToVK(),
                VK.VK_F => GIActions.PickUpOrInteract.ToActionKey().ToVK(),
                VK.VK_Z => GIActions.QuickUseGadget.ToActionKey().ToVK(),
                VK.VK_T => GIActions.InteractionInSomeMode.ToActionKey().ToVK(),
                VK.VK_V => GIActions.QuestNavigation.ToActionKey().ToVK(),
                VK.VK_P => GIActions.AbandonChallenge.ToActionKey().ToVK(),
                VK.VK_1 => GIActions.SwitchMember1.ToActionKey().ToVK(),
                VK.VK_2 => GIActions.SwitchMember2.ToActionKey().ToVK(),
                VK.VK_3 => GIActions.SwitchMember3.ToActionKey().ToVK(),
                VK.VK_4 => GIActions.SwitchMember4.ToActionKey().ToVK(),
                VK.VK_5 => GIActions.SwitchMember5.ToActionKey().ToVK(),
                VK.VK_TAB => GIActions.ShortcutWheel.ToActionKey().ToVK(),
                VK.VK_B => GIActions.OpenInventory.ToActionKey().ToVK(),
                VK.VK_C => GIActions.OpenCharacterScreen.ToActionKey().ToVK(),
                VK.VK_M => GIActions.OpenMap.ToActionKey().ToVK(),
                VK.VK_F1 => GIActions.OpenAdventurerHandbook.ToActionKey().ToVK(),
                VK.VK_F2 => GIActions.OpenCoOpScreen.ToActionKey().ToVK(),
                VK.VK_F3 => GIActions.OpenWishScreen.ToActionKey().ToVK(),
                VK.VK_F4 => GIActions.OpenBattlePassScreen.ToActionKey().ToVK(),
                VK.VK_F5 => GIActions.OpenTheEventsMenu.ToActionKey().ToVK(),
                VK.VK_F6 => GIActions.OpenTheSettingsMenu.ToActionKey().ToVK(),
                VK.VK_F7 => GIActions.OpenTheFurnishingScreen.ToActionKey().ToVK(),
                VK.VK_F8 => GIActions.OpenStellarReunion.ToActionKey().ToVK(),
                VK.VK_J => GIActions.OpenQuestMenu.ToActionKey().ToVK(),
                VK.VK_Y => GIActions.OpenNotificationDetails.ToActionKey().ToVK(),
                VK.VK_RETURN => GIActions.OpenChatScreen.ToActionKey().ToVK(),
                VK.VK_U => GIActions.OpenSpecialEnvironmentInformation.ToActionKey().ToVK(),
                VK.VK_G => GIActions.CheckTutorialDetails.ToActionKey().ToVK(),
                VK.VK_LMENU => GIActions.ShowCursor.ToActionKey().ToVK(),
                VK.VK_L => GIActions.OpenPartySetupScreen.ToActionKey().ToVK(),
                VK.VK_O => GIActions.OpenFriendsScreen.ToActionKey().ToVK(),
                VK.VK_OEM_2 => GIActions.HideUI.ToActionKey().ToVK(),
                // 其他按键（保留的？）不作转换
                _ => source,
            };
        }
        return source;
    }


}