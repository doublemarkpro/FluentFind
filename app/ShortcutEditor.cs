using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
namespace FluentFind;

public sealed partial class SettingsPanel
{
    internal ShortcutMap KeysDraft { get; private set; } = null!;
    internal bool? TrayChoice { get; private set; }
    readonly Dictionary<ShortcutAction, (Button Edit, Button Reset)> _keyRows = [];
    SearchShortcut _registration = null!;
    StartupRegistration? _startup;
    bool _startupEnabled;
    ShortcutCommand? _editing;
    bool _syncKeys, _temporary, _retryWake, _modifierOnly;
    readonly uint[] _mainKeys = KeyChord.Keys.Keys.ToArray();

    void ConfigureKeys(Preferences prefs, SearchShortcut registration)
    {
        KeysDraft = ShortcutMap.Load(prefs);
        _registration = registration;
        _temporary = prefs.Temporary;
        TrayChoice = prefs.CloseToTray;
        Shortcut.IsEnabled = CloseToTray.IsEnabled = !_temporary;
        if (_temporary) StartupNote.Text = "临时窗口无法修改开机启动设置。";
        else
        {
            _startup = new StartupRegistration();
            var state = _startup.Read();
            StartAtLogin.IsChecked = _startupEnabled = state.Enabled;
            StartAtLogin.IsEnabled = state.Error == null;
            StartupNote.Text = state.Error ?? "";
            ToolTipService.SetToolTip(StartAtLogin, state.Error ?? "若已在 Windows 的“启动应用”中禁用，请在那里重新启用。");
        }
        AutomationProperties.SetHelpText(StartAtLogin, StartupNote.Text);
        MainKey.ItemsSource = KeyChord.Keys.Values.ToArray();
        MainKey.SelectionChanged += (_, _) => ManualKeyChanged(MainKey, null);
        Recorder.GotFocus += (_, _) => { _modifierOnly = false; RecordHint.Text = "请按下新的快捷键"; };
        Recorder.LostFocus += (_, _) => RecordHint.Text = "点击这里重新录入";
        foreach (var command in ShortcutMap.Commands)
        {
            var row = WakeRow;
            if (command.Action != ShortcutAction.Wake)
            {
                if (CommandRows.Children.Count > 0)
                    CommandRows.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] });
                row = new Grid { Padding = new(12, 5, 12, 5), ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new());
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = command.Label, VerticalAlignment = VerticalAlignment.Center });
                CommandRows.Children.Add(row);
            }
            var edit = new Button { Width = 180, FontSize = 13, HorizontalContentAlignment = HorizontalAlignment.Center };
            edit.Click += (_, _) => BeginEdit(command);
            Grid.SetColumn(edit, 1);
            row.Children.Add(edit);
            var reset = Segment($"还原{command.Label}", new FontIcon { Glyph = "\uE7A7", FontSize = 13 }, 32, () =>
            {
                if (Check(command, command.Default) is string error) { Message(error, true); return; }
                KeysDraft[command.Action] = command.Default;
                RefreshKeys();
                Message($"{command.Label} 已还原为 {command.Default}，保存后生效。");
            });
            ToolTipService.SetToolTip(reset, $"还原为 {command.Default}");
            Grid.SetColumn(reset, 2);
            row.Children.Add(reset);
            _keyRows.Add(command.Action, (edit, reset));
        }
        RefreshKeys();
    }

    void RefreshKeys()
    {
        Shortcut.IsChecked = KeysDraft.Enabled && !_temporary;
        UpdateTrayHint();
        foreach (var command in ShortcutMap.Commands)
        {
            var (edit, reset) = _keyRows[command.Action];
            var value = KeysDraft[command.Action];
            edit.Content = value.ToString();
            AutomationProperties.SetName(edit, $"修改{command.Label}，当前 {value}");
            edit.IsEnabled = !_temporary || command.Action != ShortcutAction.Wake;
            reset.IsEnabled = edit.IsEnabled && command.Default != value;
        }
    }

    void Message(string text, bool error = false)
    {
        KeyMessage.Visibility = !error && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        KeyWarning.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        if (error)
        {
            KeyWarningText.Text = text;
            DispatcherQueue.TryEnqueue(() => KeyWarning.StartBringIntoView());
        }
        else KeyMessage.Text = text;
    }

    void ResetKeys()
    {
        KeysDraft = new();
        RefreshKeys();
        Message("已还原快捷键并关闭全局唤起，保存后生效。");
    }

    void ToggleWake(object sender, RoutedEventArgs e)
    {
        KeysDraft.Enabled = Shortcut.IsChecked == true;
        UpdateTrayHint();
        CheckWake();
    }

    void ToggleTray(object sender, RoutedEventArgs e)
    {
        TrayChoice = CloseToTray.IsChecked == true;
        UpdateTrayHint();
    }

    void UpdateTrayHint()
    {
        bool keep = !_temporary && (TrayChoice ?? KeysDraft.Enabled);
        CloseToTray.IsChecked = keep;
        if (StartAtLogin.IsEnabled)
        {
            StartupNote.Text = keep ? "登录 Windows 后在托盘运行，不弹出搜索窗口。" : "登录 Windows 后打开搜索窗口。";
            AutomationProperties.SetHelpText(StartAtLogin, StartupNote.Text);
        }
        WakeNote.Text = _temporary ? "按 Esc 最小化临时窗口。临时窗口不注册全局快捷键，也不会常驻托盘。" :
            !keep ? "按 Esc 保留查询并最小化窗口。关闭窗口会退出程序并释放全局快捷键。" :
            KeysDraft.Enabled ? $"按 Esc 或关闭窗口可收起到托盘，按 {KeysDraft.Global} 恢复搜索。右键托盘图标可退出。" :
            "按 Esc 或关闭窗口可收起到托盘，点击托盘图标恢复搜索。右键托盘图标可退出。";
    }

    void CheckWake()
    {
        Message("");
        if (_temporary || KeysDraft.Global is not { } chord) return;
        _retryWake = true;
        if ((KeysDraft.Conflict(ShortcutAction.Wake, chord) ?? _registration.Probe(chord)) is string error)
            Message(error, true);
    }

    void BeginEdit(ShortcutCommand command)
    {
        _editing = command;
        CommandList.Visibility = RestoreButton.Visibility = Visibility.Collapsed;
        KeyEditor.Visibility = Visibility.Visible;
        CommandTitle.Text = command.Label;
        PreviousKey.Text = $"当前  {KeysDraft[command.Action]}";
        KeyExplanation.Text = command.Action == ShortcutAction.Wake ? "保存后将启用这组全局快捷键。" : "此快捷键仅在 FluentFind 窗口内生效。";
        _dialog.DefaultButton = ContentDialogButton.None;
        SetPicker(KeysDraft[command.Action]);
        Message("");
        Body.ChangeView(null, 0, null, true);
        ArmRecorder(Recorder, null);
    }

    void ArmRecorder(object sender, RoutedEventArgs? e) => Recorder.Focus(FocusState.Programmatic);
    void CancelKey(object sender, RoutedEventArgs e) => EndEdit();
    void EndEdit()
    {
        var command = _editing!;
        _editing = null;
        _dialog.DefaultButton = ContentDialogButton.Primary;
        CommandList.Visibility = RestoreButton.Visibility = Visibility.Visible;
        KeyEditor.Visibility = Visibility.Collapsed;
        _keyRows[command.Action].Edit.Focus(FocusState.Programmatic);
        CheckWake();
    }

    void SetPicker(KeyChord value)
    {
        _syncKeys = true;
        ModCtrl.IsChecked = (value.Modifiers & KeyChord.Ctrl) != 0;
        ModAlt.IsChecked = (value.Modifiers & KeyChord.Alt) != 0;
        ModShift.IsChecked = (value.Modifiers & KeyChord.Shift) != 0;
        MainKey.SelectedIndex = (value.Modifiers & KeyChord.Win) != 0 ? -1 : Array.IndexOf(_mainKeys, value.Key);
        _syncKeys = false;
    }

    KeyChord PickerValue() => new(
        (ModCtrl.IsChecked == true ? KeyChord.Ctrl : 0) |
        (ModAlt.IsChecked == true ? KeyChord.Alt : 0) |
        (ModShift.IsChecked == true ? KeyChord.Shift : 0),
        MainKey.SelectedIndex < 0 ? 0 : _mainKeys[MainKey.SelectedIndex]);

    string? Check(ShortcutCommand command, KeyChord chord) =>
        KeysDraft.Conflict(command.Action, chord) ?? _registration.Probe(chord);

    void ManualKeyChanged(object sender, RoutedEventArgs? e)
    {
        if (_syncKeys || _editing == null) return;
        var chord = PickerValue();
        if (Check(_editing, chord) is string error) Message(error, true);
        else Message($"{chord} 可用");
    }

    void EditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editing == null || e.Key != VirtualKey.Escape || MainKey.IsDropDownOpen) return;
        e.Handled = true;
        EndEdit();
    }

    void RecordKey(object sender, KeyRoutedEventArgs e)
    {
        if (_editing == null || e.Key == VirtualKey.Tab) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        _modifierOnly = (int)e.Key is 16 or 17 or 18 or 91 or 92 or >= 160 and <= 165;
        if (_modifierOnly) return;
        var chord = MainWindow.ReadChord(e.Key);
        SetPicker(chord);
        AcceptKey(chord);
    }

    void RecordKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_editing == null || !_modifierOnly || MainWindow.ReadChord(e.Key).Modifiers != 0) return;
        _modifierOnly = false;
        // WM_HOTKEY can arrive before the queued modifier events. Keep the
        // specific conflict reported by RecordActive in that case.
        if (KeyWarning.Visibility == Visibility.Visible) return;
        _syncKeys = true;
        MainKey.SelectedIndex = -1;
        _syncKeys = false;
        Message("未收到主键，组合可能被拦截。请在下方手动选键检查冲突。", true);
    }

    // Windows routes the currently registered chord as WM_HOTKEY instead
    // of sending a key event to the focused recorder.
    internal bool RecordActive(KeyChord chord)
    {
        if (_editing == null || Recorder.FocusState == FocusState.Unfocused) return false;
        _modifierOnly = false;
        SetPicker(chord);
        AcceptKey(chord);
        return true;
    }

    void UseKey(object sender, RoutedEventArgs e) => AcceptKey(PickerValue());
    bool AcceptKey(KeyChord chord)
    {
        var command = _editing!;
        if (Check(command, chord) is string error)
        {
            Message(error, true);
            return false;
        }
        KeysDraft[command.Action] = chord;
        if (command.Action == ShortcutAction.Wake) KeysDraft.Enabled = true;
        RefreshKeys();
        EndEdit();
        Message($"{command.Label} 已改为 {chord}，保存后生效。");
        return true;
    }

    // Called for both Save and Rebuild, after all index validation. Only
    // changed local commands need a new probe. Never claim them permanently.
    internal bool ApplyKeysAndStartup(ShortcutMap original)
    {
        if (_editing != null && !AcceptKey(PickerValue())) return false;
        bool Fail(string error)
        {
            SwitchTab(Tab.Keys);
            Message(error, true);
            return false;
        }
        foreach (var c in ShortcutMap.Commands)
        {
            if (c.Action == ShortcutAction.Wake || original[c.Action] == KeysDraft[c.Action]) continue;
            if (Check(c, KeysDraft[c.Action]) is string error) return Fail(error);
        }
        if (_temporary) return true;
        bool applyWake = _retryWake || original.Global != KeysDraft.Global;
        if (applyWake && KeysDraft.Global is { } chord && KeysDraft.Conflict(ShortcutAction.Wake, chord) is string duplicate)
            return Fail(duplicate);
        string? CommitWake() => applyWake ? _registration.Apply(KeysDraft.Global) : null;
        bool enable = StartAtLogin.IsChecked == true;
        var failure = StartAtLogin.IsEnabled && enable != _startupEnabled
            ? _startup!.Apply(enable, CommitWake) : CommitWake();
        return failure == null || Fail(failure);
    }
}
