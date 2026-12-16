using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NekoBridge.Windows;

public partial class MainWindow
{
    public ClipboardSettingsModel ClipboardSettings { get; set; } = null!;
    private Button? _recordingHotkey;

    private void InitializeDiagnosticShortcut()
    {
        try
        {
            var parsed=History.HistoryHotkey.Parse(_state.Settings.InputDiagnosticHotkey??string.Empty);
            _router.SetDiagnosticShortcut(parsed.Modifiers,parsed.Key);
            _state.Settings.InputDiagnosticHotkey=parsed.Canonical;
        }
        catch(ArgumentException)
        {
            _state.Settings.InputDiagnosticHotkey="Ctrl+Alt+F8";
            Log("输入诊断快捷键无效，已恢复 Ctrl+Alt+F8。");
        }
    }
    private void SetDiagnosticShortcut(string shortcut)
    {
        var parsed=History.HistoryHotkey.Parse(shortcut);
        if(parsed.Canonical.Equals(_state.Settings.ClipboardHistoryHotkey,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("该组合键已用于剪贴板历史，请选择其他快捷键。");
        string previous=_state.Settings.InputDiagnosticHotkey;
        _state.Settings.InputDiagnosticHotkey=parsed.Canonical;
        try{_state.Save();}
        catch{_state.Settings.InputDiagnosticHotkey=previous;throw;}
        _router.SetDiagnosticShortcut(parsed.Modifiers,parsed.Key);
    }

    private void ArrangeNow_Click(object sender,RoutedEventArgs e)=>NavArr.IsChecked=true;

    public void InitializeClipboardSettings()
    {
        foreach(var check in new[]{ClipboardCheck,HistoryEnabledCheck,RecordImagesCheck,RecordFilesCheck})
            check.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget();
        MaxItemsBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        DiagnosticHotkeyButton.Content=_state.Settings.InputDiagnosticHotkey;
        ClipboardHotkeyButton.GetBindingExpression(ContentControl.ContentProperty)?.UpdateTarget();
    }
    private void Hotkey_Click(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        if(!button.Focus())return;
        _recordingHotkey=button;
        button.SetCurrentValue(ContentControl.ContentProperty,"按下组合键…");
    }
    private void RestoreHotkey(Button button)
    {
        if(button==DiagnosticHotkeyButton)button.Content=_state.Settings.InputDiagnosticHotkey;
        else button.GetBindingExpression(ContentControl.ContentProperty)?.UpdateTarget();
    }
    private async void Hotkey_KeyDown(object sender,KeyEventArgs e)
    {
        if(sender!=_recordingHotkey)return;
        e.Handled=true;
        var key=e.Key==Key.System?e.SystemKey:e.Key;
        if(key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)return;
        var button=(Button)sender;
        _recordingHotkey=null;
        try
        {
            if(key==Key.Escape)return;
            var modifiers=Keyboard.Modifiers;
            string shortcut=((modifiers&ModifierKeys.Control)!=0?"Ctrl+":"")+((modifiers&ModifierKeys.Alt)!=0?"Alt+":"")+((modifiers&ModifierKeys.Shift)!=0?"Shift+":"")+((modifiers&ModifierKeys.Windows)!=0?"Win+":"")+key;
            if(button==DiagnosticHotkeyButton)SetDiagnosticShortcut(shortcut);
            else await ClipboardSettings.SetHotkeyAsync(shortcut);
        }
        catch(Exception ex){ShowNotice("快捷键设置失败",ex.Message,false);}
        finally{if(_recordingHotkey!=button)RestoreHotkey(button);}
    }
    private void Hotkey_LostFocus(object sender,RoutedEventArgs e)
    {
        if(sender!=_recordingHotkey)return;
        _recordingHotkey=null;
        RestoreHotkey((Button)sender);
    }
    private void MaxItems_PreviewTextInput(object sender,TextCompositionEventArgs e)=>e.Handled=e.Text.Any(c=>c<'0'||c>'9');
    private void MaxItems_Pasting(object sender,DataObjectPastingEventArgs e)
    {
        if(!e.DataObject.GetDataPresent(DataFormats.UnicodeText)||e.DataObject.GetData(DataFormats.UnicodeText) is not string text||text.Any(c=>c<'0'||c>'9'))e.CancelCommand();
    }
    private async void MaxItems_LostFocus(object sender,RoutedEventArgs e)
    {
        if(!_uiReady||ClipboardSettings==null)return;
        try{await ClipboardSettings.ApplyAsync();}
        catch(Exception ex){ShowNotice("剪贴板设置失败",ex.Message,false);}
    }
}
