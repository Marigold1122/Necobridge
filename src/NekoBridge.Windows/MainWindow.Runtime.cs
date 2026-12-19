using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NekoBridge.Windows.History;
using NekoBridge.Core;
using NekoBridge.Storage;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;
using Forms = System.Windows.Forms;

namespace NekoBridge.Windows;

public partial class MainWindow : Window
{
    private readonly LocalState _state;
    private readonly BridgeNode _node;
    private readonly InputRouter _router;
    private readonly NativeDragBridge _drag;
    private readonly DragCoordinator _dragCoordinator;
    private readonly DragDiagnosticExchange _dragDiagnostics;
    private readonly DragHealthMonitor _dragHealth;
    private readonly ClipboardSync _clipboard;
    private readonly HistoryStore _historyStore;
    private readonly HistoryBridge _historyBridge;
    private HistoryHotkey? _historyHotkey;
    private HistoryWindow? _historyWindow;
    private readonly ObservableCollection<string> _logs=new();
    private readonly CancellationTokenSource _lifetime=new();
    private readonly DesktopReadiness _desktop=new();
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _pairingTimer;
    private bool _initialized,_quitting,_uiReady,_started;
    private string? _startupError;
    private Guid _screenDrag;
    private HwndSource? _hwnd;
    private readonly int _listeningPort;

    public MainWindow()
    {
        InitializeComponent();
        Loaded+=(_,_)=>UpdateDeviceWallpaper();
        Activated+=(_,_)=>UpdateDeviceWallpaper();
        _state=new LocalState();_listeningPort=_state.Settings.Port;
        _node=new BridgeNode(_state.Settings,_state.Identity,_state.Save);
        _router=new InputRouter(_node,Log,InputDiagnostics.DirectoryPath);
        InitializeDiagnosticShortcut();
        _node.LocalDevice=new DeviceDescriptor(_state.Settings.Id,_state.Settings.DeviceName,_router.Width,_router.Height,
            DropOnRelease:true,CaptureAfterCrossing:true,FileDragProtocol:FileDragMessage.CurrentVersion,
            GeometryId:Guid.NewGuid(),InputEpochId:Guid.NewGuid(),EarlyDragFeedback:true);
        _drag=new NativeDragBridge(_node,LogOnly,ShowOperationStatus);
        _dragDiagnostics=new DragDiagnosticExchange(_node,session=>DragDiagnostics.Snapshot(session,_router.DiagnosticState,_drag.DiagnosticState),
            DragDiagnostics.Remote,_lifetime.Token);
        _clipboard=new ClipboardSync(_node,()=>_state.Settings.ClipboardEnabled,Log,Dispatcher,()=>_state.Settings.ClipboardHistoryEnabled);
        _historyStore=new HistoryStore(Path.Combine(_state.DirectoryPath,"ClipboardHistory"),new HistoryRetention(_state.Settings.ClipboardHistoryMaxItems,_state.Settings.ClipboardHistoryDays,_state.Settings.ClipboardHistoryMaxBytes));
        _historyBridge=new HistoryBridge(_clipboard,_historyStore,_node,Log,kind=>_state.Settings.ClipboardHistoryEnabled&&(kind switch {"image"=>_state.Settings.ClipboardHistoryCaptureImages,"files"=>_state.Settings.ClipboardHistoryCaptureFiles,_=>true}));
        ClipboardSettings=new ClipboardSettingsModel(_state.Settings,_state.Save,_historyStore,_clipboard,SetHistoryHotkey,_lifetime.Token);
        _node.Log+=Log;
        _node.PeersChanged+=()=>UI(RefreshPeers);
        _node.MessageReceived+=ReceiveControlMessage;
        _node.TransferProgress+=(peer,progress)=>UI(()=>{TrackUpdateTransfer(peer,progress);OnProgress(progress);});
        _dragCoordinator=new DragCoordinator(_node,_router,_drag,
            action=>{if(!Dispatcher.HasShutdownStarted)Dispatcher.BeginInvoke(action);},
            LogOnly,ShowOperationStatus,SendObserved,_lifetime.Token);
        _dragCoordinator.DiagnosticsRequested+=_dragDiagnostics.Request;
        _dragHealth=new DragHealthMonitor(_router,_drag,
            action=>{if(!Dispatcher.HasShutdownStarted)Dispatcher.BeginInvoke(action);},
            (session,state)=>DragDiagnostics.Stage(session,"session-health "+state));
        _router.ActiveChanged+=id=>UI(RefreshStatus);
        _router.EmergencyReturned+=()=>UI(()=>{CancelDrag();Log("已通过紧急快捷键返回本机。");});
        Resources["GridBrush"]=MakeGrid();
        SideHost.Text=ConnHost.Text=_state.Settings.DeviceName;
        SideIp.Text=LocalAddresses();
        LocalPairingAddress.Text=SideIp.Text;
        FootLeft.Text=$"{_state.Settings.DeviceName} · 端口 {_listeningPort}";
        RefreshStartupSwitches();
        DarkCheck.IsChecked=_state.Settings.DarkTheme;
        ApplyTheme(_state.Settings.DarkTheme);
        var taskbar=DesktopReadiness.Taskbar;
        _tray=new Forms.NotifyIcon{Text="NekoBridge · 局域网键鼠共享",Icon=new System.Drawing.Icon(Application.GetResourceStream(new Uri("pack://application:,,,/Assets/nekobridge.ico")).Stream),Visible=true};
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("显示 NekoBridge",null,(_,_)=>UI(ShowWindow));
        menu.Items.Add("剪贴板历史",null,(_,_)=>UI(ShowClipboardHistory));
        menu.Items.Add("暂停 / 恢复共享",null,(_,_)=>UI(TogglePause));
        menu.Items.Add("回到本机",null,(_,_)=>UI(()=>{_router.ReturnLocal();CancelDrag();}));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出 NekoBridge",null,(_,_)=>UI(Quit));
        _tray.ContextMenuStrip=menu;_tray.DoubleClick+=(_,_)=>UI(ShowWindow);
        _pairingTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        CheckDesktop(taskbar,initial:true);
        _pairingTimer.Tick+=(_,_)=>{CheckDesktop(DesktopReadiness.Taskbar);if(IsVisible)RefreshStatus();};
        _pairingTimer.Start();
        IsVisibleChanged+=(_,_)=>RefreshPresentationResources();
        StateChanged+=(_,_)=>RefreshPresentationResources();
        Loaded+=(_,_)=>StartNode();
        Closing+=OnClosing;
        _uiReady=true;InitializeClipboardSettings();RefreshPeers();
        RefreshPresentationResources();
        _=CheckUpdatesAsync();
        Loaded+=(_,_)=>{NavConn.IsChecked=true;Nav_Checked(NavConn,new RoutedEventArgs());Layout();};
    }
    private void CheckDesktop(nint taskbar,bool initial=false)
    {
        var shell=DesktopReadiness.GetShellWindow();
        var state=_desktop.Observe(shell,taskbar,Environment.TickCount64);
        if(initial||state.ShellChanged)
        {
            _drag.DesktopChanged(shell);
            if(DragSourceAccess.Elevated)
                DragDiagnostics.Stage(Guid.Empty,shell==0?"desktop-shell-waiting":"desktop-shell-detected");
        }
        if(state.Warn&&DragSourceAccess.Elevated)
        {
            DragDiagnostics.Stage(Guid.Empty,"desktop-shell-pending");
            ShowOperationStatus("正在等待 Windows 桌面，文件拖放暂不可用。其他共享功能不受影响。");
        }
        if(!initial&&state.RefreshTray)
        {
            try{_tray.Visible=false;_tray.Visible=true;}
            catch(Win32Exception ex){App.LogFailure(ex);LogOnly("恢复托盘图标失败："+ex.Message);}
        }
    }
    internal void InitializeInBackground(string? startupWarning)
    {
        StartNode();
        if(startupWarning!=null)NotifyStartupWarning(startupWarning);
    }
    internal void RepairStartupRegistration(bool useNormalStartup, bool scheduled)
    {
        var settings = _state.Settings;
        bool administrator = settings.StartWithWindows && settings.StartWithWindowsAsAdministrator;
        try
        {
            if (administrator && !useNormalStartup && !scheduled)
            {
                try { new AdministratorStartup().EnsureRegistered(); }
                catch (Exception ex)
                {
                    App.LogFailure(ex);
                    NotifyStartupWarning("管理员自启未获授权或注册失败，已改为普通权限自启。可在设置中重新开启。");
                    useNormalStartup = true;
                }
            }
            DataLocation.SyncStartupCommand(Environment.ProcessPath!, settings.StartWithWindows && (!administrator || useNormalStartup));
            if (useNormalStartup)
            {
                settings.StartWithWindowsAsAdministrator = false;
                _state.Save();
                RefreshStartupSwitches();
                new AdministratorStartup().Remove(Environment.ProcessPath!);
            }
        }
        catch (Exception ex)
        {
            App.LogFailure(ex);
            NotifyStartupWarning("无法同步 Windows 开机启动项，详情已写入本地日志。");
        }
    }
    private void NotifyStartupWarning(string message)
    {
        ShowOperationStatus(message);
        _tray.ShowBalloonTip(5000,"NekoBridge 开机启动",message,Forms.ToolTipIcon.Warning);
    }
    private async void StartNode()
    {
        if(_initialized)return;_initialized=true;
        try
        {
            _ = new WindowInteropHelper(this).EnsureHandle();
            await _router.Ready;
            await _node.StartAsync(_lifetime.Token);
            _hwnd=HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwnd?.AddHook(WindowMessages);
            if(_hwnd!=null)
            {
                _historyHotkey=new HistoryHotkey(_hwnd,ShowClipboardHistory);
                try{_historyHotkey.Set(_state.Settings.ClipboardHistoryHotkey);}
                catch(Exception ex){Log($"历史快捷键注册失败：{ex.Message}；可从托盘打开并修改。");}
            }
            if(!AddClipboardFormatListener(new WindowInteropHelper(this).Handle))Log("无法监听剪贴板，其他共享功能不受影响。");
            _started=true;RefreshStatus();
            Log($"已监听局域网端口 {_listeningPort}，设备身份已固定。首次连接需开启配对。");
            foreach(var peer in _state.Settings.Peers.ToArray())
            {
                try{await _node.ConnectAsync($"{peer.Host}:{peer.Port}",null,_lifetime.Token);}
                catch(Exception ex){Log($"重连 {peer.Name} 失败：{ex.Message}");}
            }
        }
        catch(Exception ex){_startupError=ex.Message;_router.SetPaused(true);PauseToggle.IsChecked=true;RefreshStatus();Log(ex.Message);ShowNotice("启动失败",ex.Message,false);}
    }
    private void UI(Action action)
    {
        if(Dispatcher.HasShutdownStarted)return;
        Dispatcher.BeginInvoke(action,DispatcherPriority.Normal);
    }
    private void Log(string message)=>WriteLog(message,message.Contains("失败")||message.Contains("拒绝")||message.Contains("取消"));
    private void LogOnly(string message)=>WriteLog(message,false);
    private void ShowOperationStatus(string message)=>WriteLog(message,true);
    private void WriteLog(string message,bool showStatus)=>UI(()=>
    {
        _logs.Insert(0,$"{DateTime.Now:HH:mm:ss}  {message}");
        while(_logs.Count>200)_logs.RemoveAt(_logs.Count-1);
        if(showStatus){TransferText.Text=message;TransferText.ToolTip=message;}
    });
    private string NameOf(Guid id)=>id==_node.LocalId?_state.Settings.DeviceName:_node.Peers.FirstOrDefault(p=>p.Id==id)?.DisplayName??"未知设备";
    private string LocalAddresses()
    {
        string[] addresses= Dns.GetHostAddresses(Dns.GetHostName()).Where(a=>a.AddressFamily==AddressFamily.InterNetwork&&!IPAddress.IsLoopback(a)).Select(a=>$"{a}:{_listeningPort}").ToArray();
        return addresses.Length==0?$"未找到局域网 IPv4 地址 · 端口 {_listeningPort}":string.Join("\n",addresses);
    }
    private void RefreshPeers()
    {
        if(_screenDrag!=Guid.Empty)FinishScreenDrag(false);
        var peers=_node.Peers.ToArray();RefreshPeerCards(peers);
        var saved=SyncOnPeers(peers);
        _router.SetLayout(saved);
        _screens.Clear();
        foreach(var cell in saved)
        {
            var peer=peers.FirstOrDefault(p=>p.Id==cell.Id);
            if(cell.Id!=_node.LocalId&&peer==null)continue;
            bool local=cell.Id==_node.LocalId;
            int width=local?_router.Width:Math.Max(1,peer!.Width),height=local?_router.Height:Math.Max(1,peer!.Height);
            _screens.Add(new ScreenItem{Id=cell.Id,Name=NameOf(cell.Id),Primary=local,Online=local||peer!.IsConnected,
                Column=cell.Column,Row=cell.Row,PixelWidth=width,PixelHeight=height,Res=$"{width} × {height}"});
        }
        Screens.ItemsSource=_screens;Layout();
        ScreenCount.Text=$"{_screens.Count} 台设备";
        RefreshStatus();
    }
    private void RefreshStatus()
    {
        if(!_uiReady||!IsVisible||WindowState==WindowState.Minimized)return;
        int online=_node.Peers.Count(p=>p.IsConnected);
        bool paused=_router.Paused;
        StateText.Text=_startupError!=null?"启动失败":!_started?"正在启动":paused?"共享已暂停":online>0?"已连接":"仅本机";
        StateSub.Text=$"{online} 台在线 · 控制 {NameOf(_router.OwnerId!=Guid.Empty?_router.OwnerId:_router.ActiveId)}";
        ShareText.Text=!_started?"共享未启动":paused?"已暂停":"共享已就绪";
        ShareText.Foreground=(Brush)FindResource(paused?"Vein":"Muted");
        StateDot.Stroke=(Brush)FindResource(_startupError!=null?"Vein":online>0?"LimeDeep":"Muted");
        bool pairing=_node.PairingEnabled;
        PairingCodeText.Text=pairing?_node.PairingKey:"未开启";
        CardAction.Content=pairing?"关闭配对":"开启配对 →";
        CardAction.IsEnabled=_started;
        RefreshConnectionFlow();
    }
    private async void Connect_Click(object sender,RoutedEventArgs e)
    {
        if(_connecting||!_started)return;
        using var attempt=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _guideConnectStop=attempt;_connecting=true;_connectionSucceeded=false;
        ConnectionFeedback.Text="正在连接…";RefreshConnectionFlow();
        try
        {
            await _node.ConnectAsync(JoinAddress.Text.Trim(),JoinCode.Password,attempt.Token);
            if(!ReferenceEquals(_guideConnectStop,attempt))return;
            JoinCode.Clear();_connectionSucceeded=true;ConnectionFeedback.Text="连接成功。";RefreshPeers();
        }
        catch(OperationCanceledException)when(attempt.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(ReferenceEquals(_guideConnectStop,attempt)){ConnectionFeedback.Text=$"连接失败：{ex.Message}";Log(ConnectionFeedback.Text);}
        }
        finally
        {
            if(ReferenceEquals(_guideConnectStop,attempt)){_guideConnectStop=null;_connecting=false;if(!_quitting)RefreshConnectionFlow();}
        }
    }
    private void Pairing_Click(object sender,RoutedEventArgs e)
    {
        _node.PairingEnabled=!_node.PairingEnabled;
        _pairingStarted=_node.PairingEnabled?DateTime.UtcNow:null;
        _guideOpenedPairing=_node.PairingEnabled;
        PairingCodeText.Text=_node.PairingEnabled?_node.PairingKey:"未开启";
        CardAction.Content=_node.PairingEnabled?"关闭配对":"开启配对";
        RefreshStatus();
        Log(_node.PairingEnabled?"已临时开启配对，请只向可信电脑提供密钥。":"已关闭配对。");
    }
    private async void Discover_Click(object sender,RoutedEventArgs e)
    {
        NearbyButton.IsEnabled=false;
        try
        {
            var nearby=await _node.DiscoverAsync(_lifetime.Token);NearbyList.ItemsSource=nearby;
            ConnectionFeedback.Text=nearby.Count==0?"未找到附近设备，可手动填写地址。":"选择对方设备，再填写安全密钥。";
        }
        catch(Exception ex){ConnectionFeedback.Text=$"查找失败：{ex.Message}";Log(ConnectionFeedback.Text);}
        finally{NearbyButton.IsEnabled=true;}
    }
    private void Nearby_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(NearbyList.SelectedItem is DiscoveredPeer p)JoinAddress.Text=$"{p.Host}:{p.Port}";
    }
    private void Pause_Click(object sender,RoutedEventArgs e)=>TogglePause();
    private void TogglePause(){PauseToggle.IsChecked=!(PauseToggle.IsChecked==true);}
    private void ReturnLocal_Click(object sender,RoutedEventArgs e){_router.ReturnLocal();CancelDrag();}
    private void RemovePeer_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not FrameworkElement{DataContext:PeerCard peer})return;
        if(_peerRequests.Contains(peer.Id))return;
        if(!ShowNotice("移除设备",$"移除 {peer.Name} 的信任与连接？再次使用需要重新配对。",true))return;
        _router.ReturnLocal();CancelDrag();_node.Disconnect(peer.Id,true);_peerCards.Remove(peer.Id);RefreshPeers();
    }
    private void ReceiveControlMessage(Guid peer,ControlMessage message)
    {
        if(message.Kind is "dragdiag-request1" or "dragdiag-result1")return;
        if(message.Kind is "enter" or "leave" or "move" or "key" or "button" or "wheel" or "keepalive" or "yield")
        {
            if(_quitting)return;
            try{_router.Accept(peer,message);}
            catch(Exception ex){DragDiagnostics.Failure("input-"+message.Kind,ex);Log($"远端输入失败 [{message.Kind}, 0x{ex.HResult:X8}]：{ex.Message}");}
        }
        else if(!_dragCoordinator.Receive(peer,message))UI(()=>HandleMessage(peer,message));
    }
    private async void HandleMessage(Guid peer,ControlMessage m)
    {
        try
        {
            switch(m.Kind)
            {
                case "layout2":ReceiveLayout(peer,m);break;
                case "layout":Log("排列同步需要两端都更新到 1.01。");break;
                case "manualoffer":
                    await _node.SendAsync(peer,new ControlMessage{Kind="manualdone",Id=m.Id},_lifetime.Token);
                    Log("已拒绝旧版手动发送请求；请使用桌面或资源管理器跨屏拖放。");break;
                case "manualdone":_node.RevokeOffer(m.Id);break;
                case "clipboard":
                    _clipboard.Receive(peer,m);
                    break;
                default:_router.Accept(peer,m);break;
            }
        }
        catch(OperationCanceledException){Log("操作已取消。");}
        catch(Exception ex){DragDiagnostics.Failure("remote-"+m.Kind,ex);Log($"远端操作失败 [{m.Kind}, 0x{ex.HResult:X8}]：{ex.Message}");}
    }
    private void CancelDrag()=>_dragCoordinator.Cancel();
    private async void SendObserved(Guid peer,ControlMessage message)
    {
        try{await _node.SendAsync(peer,message,_lifetime.Token);}catch(Exception ex){if(!_quitting)Log($"发送失败：{ex.Message}");}
    }
    private void OnProgress(FileTransferProgress p)
    {
        string line=$"{p.State} · {p.Name} · {FormatBytes(p.Bytes)} / {FormatBytes(p.TotalBytes)}";
        TransferText.Text=line;TransferText.ToolTip=line;
        TransferBar.Width=ActualWidth*(p.TotalBytes>0?Math.Clamp(p.Bytes/(double)p.TotalBytes,0,1):0);
    }
    private static string FormatBytes(long bytes)=>bytes>=1073741824?$"{bytes/1073741824d:F2} GB":bytes>=1048576?$"{bytes/1048576d:F1} MB":bytes>=1024?$"{bytes/1024d:F1} KB":$"{bytes} B";
    private void RefreshStartupSwitches()
    {
        bool ready = _uiReady;
        _uiReady = false;
        StartWithWindowsCheck.IsChecked = _state.Settings.StartWithWindows;
        StartupAdministratorCheck.IsChecked = _state.Settings.StartWithWindows && _state.Settings.StartWithWindowsAsAdministrator;
        _uiReady = ready;
    }

    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        var settings = _state.Settings;
        bool previous = settings.StartWithWindows;
        bool previousAdministrator = settings.StartWithWindowsAsAdministrator;
        bool startup = StartWithWindowsCheck.IsChecked == true;
        bool administrator = startup && StartupAdministratorCheck.IsChecked == true;
        try
        {
            var previousCommand = DataLocation.ReadStartupCommand();
            var task = new AdministratorStartup();
            if (administrator) task.EnsureRegistered();
            try
            {
                DataLocation.SyncStartupCommand(Environment.ProcessPath!, startup && !administrator);
                settings.StartWithWindows = startup;
                settings.StartWithWindowsAsAdministrator = administrator;
                _state.Save();
                if (previous && previousAdministrator && !administrator) task.Remove();
            }
            catch
            {
                settings.StartWithWindows = previous;
                settings.StartWithWindowsAsAdministrator = previousAdministrator;
                DataLocation.SetStartupCommand(previousCommand);
                if (administrator && !(previous && previousAdministrator)) task.Remove(Environment.ProcessPath!);
                _state.Save();
                throw;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { ShowOperationStatus("已取消管理员自启授权。"); }
        catch (Exception ex)
        {
            App.LogFailure(ex);
            ShowNotice("开机启动设置失败", ex.Message, false);
        }
        finally { RefreshStartupSwitches(); }
    }
    private nint WindowMessages(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
    {
        if(message==0x31D)_clipboard.HandleClipboardUpdate();
        if(message==0x1A)UI(UpdateDeviceWallpaper);
        return 0;
    }
    private bool ShowNotice(string title,string text,bool confirm)
    {
        var buttons=confirm?MessageBoxButton.OKCancel:MessageBoxButton.OK;
        var icon=confirm?MessageBoxImage.Question:MessageBoxImage.Information;
        return (IsVisible?MessageBox.Show(this,text,title,buttons,icon):MessageBox.Show(text,title,buttons,icon))==MessageBoxResult.OK;
    }
    private void ShowWindow(){Show();WindowState=WindowState.Normal;RefreshStatus();Layout();Activate();}
    private void OnClosing(object? sender,CancelEventArgs e){if(!_quitting){e.Cancel=true;Hide();}}
    private async void Quit()
    {
        if(_quitting)return;_quitting=true;
        _pairingTimer.Stop();
        _dragHealth.Dispose();
        try{await _dragCoordinator.StopAsync();}
        catch(Exception ex){App.LogFailure(ex);}
        _dragDiagnostics.Dispose();
        _lifetime.Cancel();
        _historyHotkey?.Dispose();
        _historyWindow?.Hide();
        await _historyBridge.StopAsync();
        _historyWindow?.Close();
        _historyStore.Dispose();
        _clipboard.Dispose();_dragCoordinator.Dispose();_router.Dispose();_drag.Dispose();
        if(_hwnd!=null){RemoveClipboardFormatListener(_hwnd.Handle);_hwnd.RemoveHook(WindowMessages);}
        _tray.Visible=false;_tray.Dispose();
        try{await _node.DisposeAsync();}catch(Exception ex){App.LogFailure(ex);}
        _state.Identity.Dispose();_lifetime.Dispose();Close();Application.Current.Shutdown();
    }
    [DllImport("user32.dll",SetLastError=true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
}
