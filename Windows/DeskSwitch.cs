using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class KeyboardSettings {
    public bool ChatterFilterEnabled { get; set; }
    public int ChatterWindowMs { get; set; }
    public KeyboardSettings() {
        ChatterFilterEnabled = true;
        ChatterWindowMs = KeyChatterFilter.DefaultWindowMs;
    }
    public int ActiveWindowMs {
        get {
            int window = ChatterWindowMs <= 0 ? KeyChatterFilter.DefaultWindowMs : KeyChatterFilter.ClampWindowMs(ChatterWindowMs);
            return ChatterFilterEnabled ? window : 0;
        }
    }
    static string FilePath { get { return Path.Combine(DeskSwitchStorage.DirectoryPath, "keyboard.json"); } }
    public static KeyboardSettings Load() {
        if (!File.Exists(FilePath)) return new KeyboardSettings();
        var loaded = new JavaScriptSerializer().Deserialize<KeyboardSettings>(File.ReadAllText(FilePath));
        if (loaded == null) return new KeyboardSettings();
        loaded.ChatterWindowMs = loaded.ChatterWindowMs <= 0
            ? KeyChatterFilter.DefaultWindowMs
            : KeyChatterFilter.ClampWindowMs(loaded.ChatterWindowMs);
        return loaded;
    }
    public void Save() {
        ChatterWindowMs = ChatterWindowMs <= 0
            ? KeyChatterFilter.DefaultWindowMs
            : KeyChatterFilter.ClampWindowMs(ChatterWindowMs);
        string dir = DeskSwitchStorage.DirectoryPath;
        Directory.CreateDirectory(dir);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this) + Environment.NewLine);
        if (File.Exists(FilePath)) File.Delete(FilePath);
        File.Move(temp, FilePath);
    }
}

// Only controls the MSI MAG 322UPF input (VCP 0x60).
// USB sharing requires the monitor's KVM=Auto and the documented cabling.
internal static class MonitorInput {
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Physical {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Description;
    }
    delegate bool EnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr rect, EnumProc proc, IntPtr data);
    [DllImport("dxva2.dll", SetLastError=true)] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll", SetLastError=true)] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] Physical[] items);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint count, Physical[] items);
    [DllImport("dxva2.dll", SetLastError=true)] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out uint type, out uint current, out uint maximum);
    [DllImport("dxva2.dll", SetLastError=true)] static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

    static uint Access(uint? target) {
        var batches = new List<Physical[]>();
        var matches = new List<Physical>();
        using (var gate = new Mutex(false, @"Local\MSI322UPF-DeskSwitch-DDC")) {
            bool held = false;
            try {
                try { held = gate.WaitOne(3000); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new Exception("Monitor command already running. Try again.");
                bool enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr mon, IntPtr dc, IntPtr rect, IntPtr data) {
                    uint n;
                    if (!GetNumberOfPhysicalMonitorsFromHMONITOR(mon, out n) || n==0) return true;
                    var items = new Physical[n];
                    if (!GetPhysicalMonitorsFromHMONITOR(mon, n, items)) return true;
                    batches.Add(items);
                    foreach(var item in items) {
                        string name = (item.Description ?? "").Replace(" ", "");
                        if (name.Equals("MSIMAG322UPF", StringComparison.OrdinalIgnoreCase)) matches.Add(item);
                    }
                    return true;
                }, IntPtr.Zero);
                if (!enumerated) throw new Exception("Could not enumerate monitors.");
                if (matches.Count != 1) throw new Exception("Expected exactly one MSI MAG 322UPF; found " + matches.Count + ". No input changed.");
                var display = matches[0];
                if (target.HasValue) {
                    if (target.Value != 15 && target.Value != 16) throw new Exception("Only DP=15 and USB-C=16 are allowed.");
                    if (!SetVCPFeature(display.Handle, 0x60, target.Value)) throw new Win32Exception(Marshal.GetLastWin32Error(), "MSI did not accept the input command.");
                    return target.Value;
                }
                uint type, current, maximum;
                if (!GetVCPFeatureAndVCPFeatureReply(display.Handle, 0x60, out type, out current, out maximum)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read MSI input.");
                return current;
            } finally {
                foreach (var batch in batches) DestroyPhysicalMonitors((uint)batch.Length, batch);
                if (held) gate.ReleaseMutex();
            }
        }
    }
    public static uint Read() { return Access(null); }
    public static uint Set(uint value) { return Access(value); }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable {
    [DllImport("user32.dll", SetLastError=true)] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    const int PageDownReleased = 0x8001; // WM_APP+1
    readonly Action<string> action;
    readonly Action<int, string> devicesChanged;
    readonly PageDownHook pageDown;
    readonly IntPtr usbNotification;
    public HotkeyWindow(Action<string> onHotkey, Action<int, string> onDevicesChanged, int chatterWindowMs) {
        action = onHotkey;
        devicesChanged = onDevicesChanged;
        CreateHandle(new CreateParams { Caption="MSI DeskSwitch Hotkey" });
        // Ctrl+Shift+F11, MOD_NOREPEAT. F12 is reserved by Windows debuggers.
        if (!RegisterHotKey(Handle, 1, 0x4006, 0x7A)) {
            DestroyHandle();
            throw new Exception("Ctrl+Shift+F11 is already used by another app.");
        }
        try {
            pageDown = new PageDownHook(Handle, PageDownReleased, Program.Log, 30000, chatterWindowMs);
            usbNotification = KvmUsbNative.RegisterUsbNotifications(Handle);
        }
        catch {
            if (pageDown != null) pageDown.Dispose();
            UnregisterHotKey(Handle,1); DestroyHandle();
            throw;
        }
    }
    public void Refresh(PageDownRefresh reason) {if(pageDown!=null) pageDown.Refresh(reason);}
    public void SetChatterWindowMs(int windowMilliseconds) {if(pageDown!=null) pageDown.SetChatterWindowMs(windowMilliseconds);}
    public long SuppressedChatterCount { get { return pageDown!=null ? pageDown.SuppressedChatterCount : 0; } }
    protected override void WndProc(ref Message m) {
        if (m.Msg==0x312 && m.WParam.ToInt32()==1) action("Ctrl+Shift+F11");
        if (m.Msg==PageDownReleased) action("PageDown hook generation="+m.WParam.ToInt32());
        if (m.Msg==0x219) devicesChanged(m.WParam.ToInt32(), KvmUsbNative.TryReadBroadcastDevicePath(m.LParam));
        base.WndProc(ref m);
    }
    public void Dispose() {
        KvmUsbNative.UnregisterUsbNotifications(usbNotification);
        pageDown.Dispose();
        UnregisterHotKey(Handle, 1); DestroyHandle();
    }
}

internal sealed class Tray : ApplicationContext {
    readonly NotifyIcon icon;
    readonly HotkeyWindow hotkey;
    readonly Control dispatch = new Control();
    int busy;
    int wheelBusy;
    int wheelAttempts;
    int wheelGeneration;
    string lastWheelStatus;
    readonly GoXlrAudio audio;
    readonly GoXlrVolumeHook volumeHook;
    readonly HeadphonesOverlay volumeOverlay = new HeadphonesOverlay();
    readonly ToolStripMenuItem chatterMenu = new ToolStripMenuItem("Антидребезг NuPhy (50 мс)");
    readonly ToolStripMenuItem chatterStatus = new ToolStripMenuItem("Подавлено дублей: 0") {Enabled=false};
    readonly ToolStripMenuItem chatterOff = new ToolStripMenuItem("Выкл");
    readonly ToolStripMenuItem chatter30 = new ToolStripMenuItem("30 мс (мягкий)");
    readonly ToolStripMenuItem chatter50 = new ToolStripMenuItem("50 мс (рекомендуется)");
    readonly ToolStripMenuItem chatter65 = new ToolStripMenuItem("65 мс (усиленный)");
    readonly ToolStripMenuItem audioMenu = new ToolStripMenuItem("Крутилка: громкость Windows");
    readonly ToolStripMenuItem audioEnabled = new ToolStripMenuItem("Крутилка → Headphones GoXLR");
    readonly ToolStripMenuItem audioStatus = new ToolStripMenuItem("GoXLR Utility: проверка…") {Enabled=false};
    readonly ToolStripMenuItem audioDevices = new ToolStripMenuItem("Выбрать GoXLR по serial");
    readonly ToolStripMenuItem audioPort = new ToolStripMenuItem();
    GoXlrMixer[] audioMixers = new GoXlrMixer[0];
    long audioUpdateRevision = -1;
    bool audioUpdateError;
    string audioHookError;
    string lastAudioError;
    string lastAudioNotification;
    string lastOverlayError;
    readonly System.Windows.Forms.Timer wheelTimer = new System.Windows.Forms.Timer {Interval=1500};
    readonly System.Windows.Forms.Timer deviceChangeTimer = new System.Windows.Forms.Timer {Interval=400};
    readonly KvmUsbTracker usbTracker = new KvmUsbTracker(KvmUsbNative.EnumerateTrackedUsbDevices);
    KeyboardSettings keyboardSettings;
    readonly GoXlrUtilityWatchdog utilityWatchdog = new GoXlrUtilityWatchdog(new GoXlrUtilityHost(Program.Log),Program.Log);
    readonly System.Windows.Forms.Timer utilityTimer = new System.Windows.Forms.Timer {Interval=5000};
    public Tray() {
        dispatch.CreateControl();
        var menu = new ContextMenuStrip();
        menu.Items.Add("MacBook — PageDown", null, delegate { Switch(16,"tray-menu"); });
        menu.Items.Add("Windows — DisplayPort", null, delegate { Switch(15,"tray-menu"); });
        menu.Items.Add("Восстановить колёса и боковые кнопки MX Master 3S", null, delegate { RepairWheel(); });
        chatterMenu.DropDownItems.Add(chatterStatus);
        chatterMenu.DropDownItems.Add(new ToolStripSeparator());
        chatterMenu.DropDownItems.Add(chatterOff);
        chatterMenu.DropDownItems.Add(chatter30);
        chatterMenu.DropDownItems.Add(chatter50);
        chatterMenu.DropDownItems.Add(chatter65);
        menu.Items.Add(chatterMenu);
        audioMenu.DropDownItems.Add(audioStatus);
        audioMenu.DropDownItems.Add(audioEnabled);
        audioMenu.DropDownItems.Add(audioDevices);
        audioMenu.DropDownItems.Add(audioPort);
        audioMenu.DropDownItems.Add("Обновить устройства и статус",null,delegate {audio.Refresh();});
        audioMenu.DropDownItems.Add("О подключении GoXLR Utility…",null,delegate {
            MessageBox.Show("Поворот крутилки NuPhy меняет только Headphones выбранного GoXLR. Шаг — около 2%. Нажатие остаётся Delete и не выключает звук. Отдельные клавиши Volume +/−/Mute тоже управляют Headphones.\n\nНужен уже настроенный и запущенный GoXLR Utility с локальным HTTP API. Это подключение использует API GoXLR Utility. DeskSwitch не устанавливает и не запускает Utility: первый запуск Utility может загрузить профиль в устройство. Исключение: если Utility уже работает, драйвер видит GoXLR, а Utility его не подхватила (Windows загрузилась, пока USB был у Mac), DeskSwitch один раз перезапускает её с той же командной строкой.\n\nВыбери serial, затем включи крутилку. Пока функция выключена, клавиши работают обычно. Если функция включена, но GoXLR недоступен, системная громкость не меняется.\n\nОтдельная команда Mute возвращает прежний уровень только в текущем подключении. После ошибки, отключения или смены настроек сохранённый уровень сбрасывается.","GoXLR Utility · Headphones",MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
        menu.Items.Add(audioMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, delegate { ExitThread(); });
        icon = new NotifyIcon { Icon=SystemIcons.Application, Text="MSI: PageDown → MacBook", ContextMenuStrip=menu, Visible=true };
        icon.DoubleClick += delegate { Switch(16,"tray-double-click"); };
        try {keyboardSettings=KeyboardSettings.Load();}
        catch(Exception error) {keyboardSettings=new KeyboardSettings(); Program.Log("Keyboard settings: "+error.Message);}
        chatterOff.Click += delegate { SaveChatter(false, keyboardSettings.ChatterWindowMs); };
        chatter30.Click += delegate { SaveChatter(true, 30); };
        chatter50.Click += delegate { SaveChatter(true, 50); };
        chatter65.Click += delegate { SaveChatter(true, 65); };
        GoXlrSettings audioSettings;
        try {audioSettings=GoXlrSettings.Load();}
        catch(Exception error) {audioSettings=new GoXlrSettings(); Program.Log("GoXLR settings: "+error.Message);}
        audio=new GoXlrAudio(audioSettings,AudioUpdate);
        try {volumeHook=new GoXlrVolumeHook(audio);}
        catch(Exception error) {
            audioHookError=error.Message;
            audioSettings.Enabled=false; audio.Configure(audioSettings);
            audioStatus.Text=error.Message; Program.Log("GoXLR hook: "+error.Message);
        }
        audioEnabled.Click += delegate {
            var value=audio.Settings; value.Enabled=!value.Enabled; SaveAudio(value);
        };
        audioPort.Click += delegate {ChooseAudioPort();};
        menu.Opening += delegate {UpdateChatterMenu(); UpdateAudioMenu();};
        UpdateChatterMenu(); UpdateAudioMenu(); audio.Refresh();
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.SessionSwitch += SessionChanged;
        wheelTimer.Tick += delegate {
            if(wheelBusy!=0) return;
            if(wheelAttempts>0) {wheelAttempts--; RepairWheel();}
            else wheelTimer.Stop();
        };
        deviceChangeTimer.Tick += delegate {
            deviceChangeTimer.Stop();
            if(!usbTracker.ConsumeChanged()) return;
            volumeOverlay.Dismiss();
            if(hotkey!=null) hotkey.Refresh(PageDownRefresh.UsbChanged);
            ScheduleWheelRepair();
            audio.HardwareChanged();
            utilityWatchdog.DeviceChanged();
        };
        hotkey = new HotkeyWindow(
            delegate(string source) {Switch(16,source);},
            delegate(int wParam, string devicePath) {
                if(usbTracker.NoteWindowMessage(wParam, devicePath)) {
                    deviceChangeTimer.Stop();
                    deviceChangeTimer.Start();
                }
            },
            keyboardSettings.ActiveWindowMs);
        ScheduleWheelRepair();
        // Windows booted while GoXLR was on the Mac: Utility may miss its later arrival.
        utilityTimer.Tick += delegate {CheckUtility();};
        utilityWatchdog.DeviceChanged(); utilityTimer.Start();
    }
    void CheckUtility() {
        if(!utilityWatchdog.Due) return;
        var config=audio.Settings;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                if(utilityWatchdog.Check(config.Serial,config.Port)==GoXlrWatchdogResult.Restarted) audio.HardwareChanged();
            } catch(Exception error) {Program.Log("GoXLR watchdog: "+error.Message);}
        });
    }
    void PowerChanged(object sender,PowerModeChangedEventArgs e) {
        volumeOverlay.Dismiss();
        if(e.Mode==PowerModes.Suspend) audio.Suspend(true);
        if(e.Mode==PowerModes.Resume) {
            if(hotkey!=null) hotkey.Refresh(PageDownRefresh.Resume);
            audio.Suspend(false); ScheduleWheelRepair(); utilityWatchdog.DeviceChanged();
        }
    }
    void SessionChanged(object sender,SessionSwitchEventArgs e) {
        volumeOverlay.Dismiss();
        switch(e.Reason) {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.SessionLogoff:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                audio.SuspendSession(true); break;
            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.SessionLogon:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                if(hotkey!=null) hotkey.Refresh(PageDownRefresh.SessionActive);
                audio.SuspendSession(false); break;
        }
    }
    void AudioUpdate(GoXlrUpdate update) {
        if(dispatch.IsDisposed) return;
        try {dispatch.BeginInvoke((Action)delegate {
            if(dispatch.IsDisposed || update.Revision!=audio.Revision) return;
            audioStatus.Text=audioHookError??update.Status;
            audioUpdateRevision=update.Revision; audioUpdateError=update.Error;
            audioMixers=update.Mixers; UpdateAudioMenu();
            if(update.Error || !audio.OwnsVolumeKeys) volumeOverlay.Dismiss();
            else if(volumeHook!=null && update.ConfirmedHeadphones.HasValue) {
                try {volumeOverlay.ShowLevel(update.ConfirmedHeadphones.Value); lastOverlayError=null;}
                catch(Win32Exception error) {
                    volumeOverlay.Dismiss();
                    if(error.Message!=lastOverlayError) Program.Log("Volume overlay: "+error.Message);
                    lastOverlayError=error.Message;
                }
            }
            if(update.Error && update.Status!=lastAudioError) {
                Program.Log("GoXLR: "+update.Status);
            }
            if(update.NotifyError && update.Status!=lastAudioNotification && audio.Settings.Enabled) {
                icon.ShowBalloonTip(6000,"GoXLR · Headphones",update.Status,ToolTipIcon.Warning);
                lastAudioNotification=update.Status;
            } else if(!update.Error) lastAudioNotification=null;
            lastAudioError=update.Error?update.Status:null;
        });} catch(InvalidOperationException) { }
    }
    void UpdateAudioMenu() {
        var value=audio.Settings;
        audioEnabled.Checked=value.Enabled;
        audioEnabled.Enabled=volumeHook!=null && value.Serial.Length>0;
        audioPort.Text="Локальный API: 127.0.0.1:"+value.Port+"…";
        audioDevices.DropDownItems.Clear();
        bool found=false;
        foreach(var mixer in audioMixers) {
            string serial=mixer.Serial;
            var item=new ToolStripMenuItem(mixer.Name+" · "+serial) {Checked=serial==value.Serial};
            item.Click += delegate {var chosen=audio.Settings; chosen.Serial=serial; SaveAudio(chosen);};
            audioDevices.DropDownItems.Add(item); if(serial==value.Serial) found=true;
        }
        if(value.Serial.Length>0 && !found) audioDevices.DropDownItems.Add(new ToolStripMenuItem(value.Serial+" · не подключён") {Checked=true,Enabled=false});
        if(audioMixers.Length==0) audioDevices.DropDownItems.Add(new ToolStripMenuItem("Устройств нет — проверь GoXLR Utility") {Enabled=false});
        if(volumeHook==null) audioMenu.Text="Крутилка: клавиши GoXLR не подключены";
        else if(!value.Enabled) audioMenu.Text="Крутилка: громкость Windows";
        else if(!audio.OwnsVolumeKeys) audioMenu.Text="Крутилка: GoXLR на паузе";
        else if(audioUpdateRevision!=audio.Revision) audioMenu.Text="Крутилка: проверка GoXLR…";
        else if(audioUpdateError || !found) audioMenu.Text="Крутилка: GoXLR недоступен";
        else audioMenu.Text="Крутилка: Headphones GoXLR";
    }
    void SaveChatter(bool enabled, int windowMs) {
        keyboardSettings.ChatterFilterEnabled = enabled;
        keyboardSettings.ChatterWindowMs = windowMs;
        try {
            keyboardSettings.Save();
            if (hotkey != null) hotkey.SetChatterWindowMs(keyboardSettings.ActiveWindowMs);
            UpdateChatterMenu();
            Program.Log("Keyboard chatter filter: enabled=" + keyboardSettings.ChatterFilterEnabled + " windowMs=" + keyboardSettings.ActiveWindowMs);
        } catch (Exception error) {
            MessageBox.Show(error.Message, "Настройки клавиатуры", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
    void UpdateChatterMenu() {
        int active = keyboardSettings.ActiveWindowMs;
        long count = hotkey != null ? hotkey.SuppressedChatterCount : 0;
        chatterStatus.Text = "Подавлено дублей за сессию: " + count;
        chatterOff.Checked = active == 0;
        chatter30.Checked = active == 30;
        chatter50.Checked = active == 50;
        chatter65.Checked = active == 65;
        chatterMenu.Text = active > 0
            ? ("Антидребезг NuPhy (" + active + " мс)" + (count > 0 ? " · " + count : ""))
            : "Антидребезг NuPhy (выкл)";
    }
    void SaveAudio(GoXlrSettings value) {
        try {
            value.Save();
            volumeOverlay.Dismiss();
            if(value.Port!=audio.Settings.Port) audioMixers=new GoXlrMixer[0];
            audio.Configure(value); UpdateAudioMenu();
        } catch(Exception error) {MessageBox.Show(error.Message,"Настройки GoXLR",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    void ChooseAudioPort() {
        using(var dialog=new Form {Text="Локальный API GoXLR Utility",ClientSize=new Size(405,140),FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,StartPosition=FormStartPosition.CenterScreen}) {
            dialog.Controls.Add(new Label {Text="Адрес: 127.0.0.1   ·   Порт (по умолчанию 14564)",AutoSize=true,Location=new Point(16,15)});
            var port=new NumericUpDown {Minimum=1,Maximum=65535,Value=audio.Settings.Port,Location=new Point(16,42),Width=150};
            dialog.Controls.Add(port);
            dialog.Controls.Add(new Label {Text="После смены порта выбери GoXLR и включи ручку заново.",AutoSize=true,Location=new Point(16,73)});
            var accept=new Button {Text="Сохранить",DialogResult=DialogResult.OK,Location=new Point(207,104),Width=90};
            var cancel=new Button {Text="Отмена",DialogResult=DialogResult.Cancel,Location=new Point(303,104),Width=85};
            dialog.Controls.Add(accept); dialog.Controls.Add(cancel); dialog.AcceptButton=accept; dialog.CancelButton=cancel;
            if(dialog.ShowDialog()==DialogResult.OK) {
                var value=audio.Settings;
                if(value.Port!=(int)port.Value) {value.Port=(int)port.Value; value.Serial=""; value.Enabled=false; SaveAudio(value);}
            }
        }
    }
    void ScheduleWheelRepair() {
        if(dispatch.IsDisposed) return;
        if(dispatch.InvokeRequired) {
            try {dispatch.BeginInvoke((Action)ScheduleWheelRepair);} catch(InvalidOperationException) { }
            return;
        }
        // Let USB settle, retry briefly, then leave a working mouse alone.
        wheelGeneration++; wheelAttempts=3;
        wheelTimer.Stop(); wheelTimer.Start();
    }
    void RepairWheel() {
        if(Interlocked.Exchange(ref wheelBusy,1)!=0) return;
        int generation=wheelGeneration;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                MouseRepairResult result=WheelRepair.RunMouse(true);
                if(result.Message!=lastWheelStatus) {Program.Log(result.Message);lastWheelStatus=result.Message;}
                if(result.Complete && !dispatch.IsDisposed) try {
                    dispatch.BeginInvoke((Action)delegate {
                        if(generation==wheelGeneration) {wheelAttempts=0; wheelTimer.Stop();}
                    });
                } catch(InvalidOperationException) { }
            } catch(Exception error) {Program.Log("Mouse: "+error.Message);}
            finally {Interlocked.Exchange(ref wheelBusy,0);}
        });
    }
    void Switch(uint target,string source) {
        Program.Log("Switch request: source="+source+" target="+target);
        volumeOverlay.Dismiss();
        if (Interlocked.Exchange(ref busy, 1)!=0) {
            Program.Log("Switch ignored: previous DDC operation is still busy.");
            return;
        }
        ThreadPool.QueueUserWorkItem(delegate {
            var elapsed=System.Diagnostics.Stopwatch.StartNew();
            Program.Log("DDC start: target="+target);
            try {
                MonitorInput.Set(target);
                Program.Log("Input command accepted: "+target+" elapsed="+elapsed.ElapsedMilliseconds+"ms");
            }
            catch (Exception error) {
                Program.Log("DDC ERROR after "+elapsed.ElapsedMilliseconds+"ms: "+error.Message);
                if (!dispatch.IsDisposed) try {
                    dispatch.BeginInvoke((Action)delegate { icon.ShowBalloonTip(6000,"MSI DeskSwitch",error.Message,ToolTipIcon.Error); });
                } catch (InvalidOperationException) { }
            } finally { Interlocked.Exchange(ref busy,0); }
        });
    }
    protected override void ExitThreadCore() {
        SystemEvents.PowerModeChanged -= PowerChanged;
        SystemEvents.SessionSwitch -= SessionChanged;
        utilityTimer.Stop(); utilityTimer.Dispose();
        deviceChangeTimer.Stop(); deviceChangeTimer.Dispose();
        if(volumeHook!=null) volumeHook.Dispose(); audio.Dispose(); volumeOverlay.Dispose();
        wheelTimer.Dispose(); hotkey.Dispose(); icon.Visible=false; icon.Dispose(); dispatch.Dispose(); base.ExitThreadCore();
    }
}

internal static class Program {
    public static void Log(string message) {
        try {
            string dir=DeskSwitchStorage.DirectoryPath;
            Directory.CreateDirectory(dir);
            string file=Path.Combine(dir,"status.log");
            if (File.Exists(file) && new FileInfo(file).Length>1048576) File.WriteAllText(file,"");
            File.AppendAllText(file,DateTime.Now.ToString("s")+" "+message+Environment.NewLine);
        } catch (IOException) { }
    }
    [STAThread] public static int Main(string[] args) {
        try {
            string mode=args.Length==0?"tray":args[0].ToLowerInvariant();
            if(mode=="mouse-status" || mode=="repair-mouse") {
                MouseRepairResult result=WheelRepair.RunMouse(mode=="repair-mouse"); Log(result.Message);
                if(args.Length>1) File.WriteAllText(Path.GetFullPath(args[1]),result.Message+Environment.NewLine);
                return result.Complete?0:1;
            }
            if(mode=="wheel-status" || mode=="repair-wheel") {
                string result=WheelRepair.Run(mode=="repair-wheel"); Log(result);
                if(args.Length>1) File.WriteAllText(Path.GetFullPath(args[1]),result+Environment.NewLine);
                return result.StartsWith("MX Master 3S wheel",StringComparison.Ordinal)?0:1;
            }
            if (mode=="status") {
                string result="MSI MAG 322UPF input="+MonitorInput.Read();
                Log(result);
                if (args.Length>1) File.WriteAllText(Path.GetFullPath(args[1]),result+Environment.NewLine);
                return 0;
            }
            if (mode=="mac" || mode=="windows") { MonitorInput.Set(mode=="mac"?16u:15u); Log("Input command accepted: "+mode); return 0; }
            if (mode!="tray") throw new Exception("Usage: DeskSwitch.exe [tray|status [file]|mac|windows|mouse-status [file]|repair-mouse [file]|wheel-status [file]|repair-wheel [file]]");
            bool created;
            using (var mutex=new Mutex(true,@"Local\MSI322UPF-DeskSwitch-Tray",out created)) {
                if (!created) return 0;
                Application.EnableVisualStyles();
                using (var tray=new Tray()) { Log("Ready. PageDown -> MacBook; Ctrl+Shift+F11 backup. Settings: "+DeskSwitchStorage.DirectoryPath); Application.Run(tray); }
            }
            return 0;
        } catch (Exception error) {
            Log("ERROR "+error.Message);
            if (args.Length==0 || args[0]=="tray") MessageBox.Show(error.Message,"MSI DeskSwitch",MessageBoxButtons.OK,MessageBoxIcon.Error);
            return 1;
        }
    }
}
