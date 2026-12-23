using System;
using System.Windows.Forms;

namespace Minus700K {
internal sealed class ControllerButtonEditor : Panel {
    readonly Button assign=SettingsTheme.Button("",false),clear=SettingsTheme.Button("ui.controller.clear",false,74);
    readonly Timer timer=new Timer { Interval=15 };
    ControllerInput reader;
    int previousKeys,pendingSince,held;
    uint captureDevice;
    string pending;
    internal string Binding { get; private set; }
    internal bool Listening { get { return reader!=null; } }
    internal event EventHandler BindingChanged,CaptureChanged;
    internal ControllerButtonEditor(string title,string binding) {
        Binding=binding; Height=assign.Height; Width=280; TabStop=false;
        var slot=new Panel { Dock=DockStyle.Fill,Padding=new Padding(0,0,8,0) };
        assign.Dock=DockStyle.Fill; assign.BackColor=SettingsTheme.Input; assign.AutoEllipsis=true;
        clear.Dock=DockStyle.Right; slot.Controls.Add(assign); Controls.Add(slot); Controls.Add(clear);
        SettingsTheme.BindLanguage(this,delegate {
            assign.AccessibleName=L10n.T(title); assign.AccessibleDescription=L10n.T("ui.controller.help");
            clear.AccessibleName=L10n.T(title)+" "+L10n.T("ui.controller.clear");
            RefreshLabel();
        });
        assign.Click+=delegate {
            if(Listening) { StopListening(); return; }
            if(!assign.Focus()) return;
            reader=new ControllerInput();
            if(CaptureChanged!=null) CaptureChanged(this,EventArgs.Empty);
            previousKeys=ReadFunctionKeys();
            reader.Poll(); RefreshLabel(); timer.Start();
        };
        assign.LostFocus+=delegate { StopListening(); };
        clear.Click+=delegate { SetBinding(""); };
        timer.Tick+=delegate { ReadButton(); };
    }
    void RefreshLabel() {
        string label;
        if(!Listening) label=ControllerBinding.Label(Binding);
        else if(held!=0) label=ControllerBinding.Label(ControllerBinding.FromMask(held));
        else if(!reader.Available) label=L10n.T("ui.controller.unavailable");
        else if(reader.DeviceCount==0 && !reader.GameSirConnected) label=L10n.T("ui.controller.disconnected");
        else label=L10n.T("ui.controller.listening");
        if(assign.Text!=label) assign.Text=label;
        assign.ForeColor=Listening || !string.IsNullOrEmpty(Binding)?SettingsTheme.Accent:SettingsTheme.Muted;
        assign.FlatAppearance.BorderColor=Listening?SettingsTheme.Accent:SettingsTheme.Border;
        clear.Enabled=!string.IsNullOrEmpty(Binding);
    }
    // Only scan function keys while explicitly assigning. This also
    // works with vendor software that emits keys instead of gamepad reports.
    static int ReadFunctionKeys() {
        int mask=0;
        for(int i=0;i<24;i++) if(Native.Down((int)Keys.F1+i)) mask|=1<<i;
        return mask;
    }
    void ReadButton() {
        if(!Listening || !assign.Focused) { StopListening(); return; }
        reader.Poll();
        // A firmware mapping can reach SDL or Windows just before the
        // physical button reaches HID. Keep the existing priority window.
        if(reader.GameSirPressed.Length!=0 && (held==0 || unchecked(Environment.TickCount-pendingSince)<30)) {
            SetBinding(reader.GameSirPressed); return;
        }
        if(held!=0) {
            int current=reader.StandardState(captureDevice);
            if(current<0) { StopListening(); return; }
            // Commit the last set actually held together on this device.
            // Never combine sequential presses or wait for a fixed timeout.
            if((current&held)==held) {
                if(current!=held) { held=current; RefreshLabel(); }
                return;
            }
            pending=ControllerBinding.FromMask(held);
            held=0;
        }
        int keys=ReadFunctionKeys(),pressed=keys & ~previousKeys; previousKeys=keys;
        if(pending==null) {
            for(int i=0;i<24;i++) if((pressed&(1<<i))!=0) { pending=ControllerBinding.FunctionKey((int)Keys.F1+i); break; }
            pendingSince=Environment.TickCount;
            if(pending==null && reader.Pressed.Length!=0) {
                if(ControllerBinding.StandardBit(reader.Pressed)!=0) {
                    captureDevice=reader.PressedDevice;
                    held=reader.StandardState(captureDevice);
                } else pending=reader.Pressed;
            }
        }
        if(pending!=null && (!reader.GameSirConnected || unchecked(Environment.TickCount-pendingSince)>=30)) {
            SetBinding(pending); return;
        }
        RefreshLabel();
    }
    internal void SetBinding(string value) {
        StopListening();
        if(Binding==value) return;
        Binding=value; RefreshLabel();
        if(BindingChanged!=null) BindingChanged(this,EventArgs.Empty);
    }
    internal void StopListening() {
        if(!Listening) return;
        timer.Stop(); pending=null; held=0; captureDevice=0;
        var active=reader; reader=null; active.Dispose();
        RefreshLabel();
        if(CaptureChanged!=null) CaptureChanged(this,EventArgs.Empty);
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys keyData) {
        if(Listening && keyData==Keys.Escape) { StopListening(); return true; }
        return base.ProcessCmdKey(ref msg,keyData);
    }
    protected override void Dispose(bool disposing) {
        if(disposing) { StopListening(); timer.Dispose(); }
        base.Dispose(disposing);
    }
}
}
