using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Minus700K {
// One reader for the resident and a short-lived independent reader while binding.
// First Poll and Dispose run on the UI thread. SDL reference-counts the subsystem
// and device handles. No video subsystem, input grab or SDL event loop is needed.
internal sealed class ControllerInput : IDisposable {
    const uint GamepadSubsystem=0x2000;
    const string Library="SDL3.dll";
    [DllImport(Library)] static extern byte SDL_SetHint(string name,string value);
    [DllImport(Library)] static extern byte SDL_InitSubSystem(uint flags);
    [DllImport(Library)] static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Library)] static extern void SDL_SetGamepadEventsEnabled(byte enabled);
    [DllImport(Library)] static extern void SDL_SetJoystickEventsEnabled(byte enabled);
    [DllImport(Library)] static extern void SDL_UpdateGamepads();
    [DllImport(Library)] static extern IntPtr SDL_GetJoysticks(out int count);
    [DllImport(Library)] static extern void SDL_free(IntPtr data);
    [DllImport(Library)] static extern byte SDL_IsGamepad(uint id);
    [DllImport(Library)] static extern ushort SDL_GetJoystickVendorForID(uint id);
    [DllImport(Library)] static extern ushort SDL_GetJoystickProductForID(uint id);
    [DllImport(Library)] static extern IntPtr SDL_OpenGamepad(uint id);
    [DllImport(Library)] static extern void SDL_CloseGamepad(IntPtr pad);
    [DllImport(Library)] static extern IntPtr SDL_GetGamepadJoystick(IntPtr pad);
    [DllImport(Library)] static extern IntPtr SDL_GetGamepadBindings(IntPtr pad,out int count);
    [DllImport(Library)] static extern byte SDL_GetGamepadButton(IntPtr pad,int button);
    [DllImport(Library)] static extern short SDL_GetGamepadAxis(IntPtr pad,int axis);
    [DllImport(Library)] static extern IntPtr SDL_OpenJoystick(uint id);
    [DllImport(Library)] static extern void SDL_CloseJoystick(IntPtr stick);
    [DllImport(Library)] static extern byte SDL_JoystickConnected(IntPtr stick);
    [DllImport(Library)] static extern int SDL_GetNumJoystickButtons(IntPtr stick);
    [DllImport(Library)] static extern int SDL_GetNumJoystickHats(IntPtr stick);
    [DllImport(Library)] static extern byte SDL_GetJoystickButton(IntPtr stick,int button);
    [DllImport(Library)] static extern byte SDL_GetJoystickHat(IntPtr stick,int hat);

    readonly Dictionary<uint,Device> devices=new Dictionary<uint,Device>();
    readonly HashSet<string> lost=new HashSet<string>();
    readonly List<int> lostMasks=new List<int>();
    readonly Dictionary<string,int> chordMasks=new Dictionary<string,int>();
    readonly List<uint> removed=new List<uint>();
    readonly GameSirInput gameSir;
    bool started,failed,disposed;
    internal bool Available { get { return !disposed && ((started && !failed) || GameSirConnected); } }
    internal int DeviceCount { get { return devices.Count; } }
    internal string Pressed { get; private set; }
    internal uint PressedDevice { get; private set; }
    internal int StandardState(uint id) {
        Device device;
        return devices.TryGetValue(id,out device) ? device.Standard : -1;
    }
    internal bool GameSirConnected { get { return gameSir!=null && gameSir.Connected; } }
    internal string GameSirPressed { get; private set; }

    // Capture listens for all four buttons. The resident only needs the
    // extra HID connection when at least one of them has been assigned.
    internal ControllerInput() : this(15) {}
    ControllerInput(int mask) {
        if(mask==0) return;
        try { gameSir=new GameSirInput(mask); }
        catch(Exception e) { Log.Write("GameSir input unavailable: "+e.GetType().Name); }
    }

    internal static ControllerInput Open(Settings settings) {
        int mask=0;
        bool native=false;
        foreach(string binding in new[]{settings.PushToTalkButton,settings.CancelButton,settings.ReplayButton}) {
            if(string.IsNullOrEmpty(binding) || ControllerBinding.KeyCode(binding)!=0) continue;
            native=true; mask |= GameSirInput.Bit(binding);
        }
        if(!native) return null;
        var input=new ControllerInput(mask); input.Poll(); return input;
    }
    // Parse a saved combination once per reader, not on every keyboard tick.
    int ChordMask(string binding) {
        if(string.IsNullOrEmpty(binding) || binding.IndexOf('+')<0) return 0;
        int mask;
        if(!chordMasks.TryGetValue(binding,out mask))
            chordMasks[binding]=mask=ControllerBinding.StandardMask(binding);
        return mask;
    }
    internal bool IsDown(string binding) {
        int mask=ChordMask(binding);
        if(mask!=0) {
            foreach(var device in devices.Values) if((device.Standard&mask)==mask) return true;
            return false;
        }
        if(gameSir!=null && gameSir.IsDown(binding)) return true;
        if(!string.IsNullOrEmpty(binding)) foreach(var device in devices.Values) if(device.Down.Contains(binding)) return true;
        return false;
    }
    internal bool Disconnected(string binding) {
        int mask=ChordMask(binding);
        if(mask==0) return lost.Contains(binding) && !IsDown(binding);
        foreach(int previous in lostMasks) if((previous&mask)==mask) return !IsDown(binding);
        return false;
    }
    void RememberLost(Device device) {
        lost.UnionWith(device.Down);
        // Keep devices separate: two partial holds never form a chord.
        if(device.Standard!=0) lostMasks.Add(device.Standard);
    }
    internal void Poll() {
        Pressed=GameSirPressed=""; PressedDevice=0; lost.Clear(); lostMasks.Clear();
        if(disposed) return;
        if(gameSir!=null) Pressed=GameSirPressed=gameSir.Poll(lost);
        if(failed) return;
        try {
            if(!started) {
                SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS","1");
                if(SDL_InitSubSystem(GamepadSubsystem)==0) throw new InvalidOperationException("SDL gamepad initialization failed.");
                started=true;
                SDL_SetJoystickEventsEnabled(0); SDL_SetGamepadEventsEnabled(0);
            }
            SDL_UpdateGamepads();
            int count; IntPtr ids=SDL_GetJoysticks(out count);
            if(ids==IntPtr.Zero) throw new InvalidOperationException("Cannot enumerate controllers.");
            try {
                for(int i=0;i<count;i++) {
                    uint id=unchecked((uint)Marshal.ReadInt32(ids,i*4));
                    if(devices.ContainsKey(id)) continue;
                    var device=new Device(id);
                    if(device.Connected) devices.Add(id,device); else device.Dispose();
                }
            } finally { SDL_free(ids); }
            removed.Clear();
            foreach(var pair in devices) {
                Device device=pair.Value;
                if(!device.Connected) {
                    RememberLost(device); removed.Add(pair.Key); device.Dispose();
                    continue;
                }
                string edge=device.Read(gameSir);
                if(Pressed.Length==0 && edge.Length!=0) { Pressed=edge; PressedDevice=pair.Key; }
            }
            foreach(uint id in removed) devices.Remove(id);
        } catch(Exception error) {
            // Keep the keyboard worker running even if native support is missing.
            failed=true; Pressed=GameSirPressed;
            foreach(var device in devices.Values) RememberLost(device);
            CloseDevices();
            Log.Write("controller input unavailable: "+error.GetType().Name);
        }
    }
    void CloseDevices() {
        foreach(var device in devices.Values) device.Dispose();
        devices.Clear();
    }
    public void Dispose() {
        if(disposed) return;
        disposed=true;
        if(gameSir!=null) gameSir.Dispose();
        CloseDevices();
        if(started) SDL_QuitSubSystem(GamepadSubsystem);
    }

    sealed class Device : IDisposable {
        readonly IntPtr pad,stick;
        readonly ushort gameSirProduct;
        readonly string[] rawButtons;
        readonly string[,] hats;
        readonly HashSet<string> heldOnConnect=new HashSet<string>();
        internal readonly HashSet<string> Down=new HashSet<string>();
        internal int Standard { get; private set; }
        bool baseline=true;
        int deferred;
        string edge;
        internal bool Connected { get { return stick!=IntPtr.Zero && SDL_JoystickConnected(stick)!=0; } }
        internal Device(uint id) {
            if(SDL_GetJoystickVendorForID(id)==GameSirHid.Vendor) gameSirProduct=SDL_GetJoystickProductForID(id);
            if(SDL_IsGamepad(id)!=0) pad=SDL_OpenGamepad(id);
            stick=pad==IntPtr.Zero?SDL_OpenJoystick(id):SDL_GetGamepadJoystick(pad);
            if(stick==IntPtr.Zero) return;
            try {
                rawButtons=new string[Math.Max(0,SDL_GetNumJoystickButtons(stick))];
                for(int i=0;i<rawButtons.Length;i++) rawButtons[i]=ControllerBinding.Button(i);
                hats=new string[Math.Max(0,SDL_GetNumJoystickHats(stick)),4];
                for(int i=0;i<hats.GetLength(0);i++) for(int d=0;d<4;d++) hats[i,d]=ControllerBinding.Hat(i,d);
                if(pad!=IntPtr.Zero) ExcludeMappedInputs();
            } catch { Dispose(); throw; }
        }
        // Avoid exposing two names for a mapped control. Keep every additional
        // physical button, even if SDL has no standard gamepad name for it.
        void ExcludeMappedInputs() {
            int count; IntPtr bindings=SDL_GetGamepadBindings(pad,out count);
            if(bindings==IntPtr.Zero) return;
            try {
                for(int i=0;i<count;i++) {
                    // SDL_GamepadBinding starts with input_type followed by
                    // the input union (button index or hat index + mask).
                    IntPtr item=Marshal.ReadIntPtr(bindings,i*IntPtr.Size);
                    int type=Marshal.ReadInt32(item),index=Marshal.ReadInt32(item,4);
                    if(index<0) continue;
                    if(type==1 && index<rawButtons.Length) rawButtons[index]=null;
                    if(type==3 && index<hats.GetLength(0)) {
                        int mask=Marshal.ReadInt32(item,8);
                        for(int d=0;d<4;d++) if((mask&(1<<d))!=0) hats[index,d]=null;
                    }
                }
            } finally { SDL_free(bindings); }
        }
        bool Track(string name,bool pressed) {
            if(!pressed) { heldOnConnect.Remove(name); Down.Remove(name); return false; }
            if(baseline) { heldOnConnect.Add(name); return false; }
            if(heldOnConnect.Contains(name)) return false;
            if(Down.Add(name) && edge.Length==0) edge=name;
            return true;
        }
        bool Trigger(string name,int axis) {
            // Hysteresis keeps small pressure changes from splitting a recording.
            bool held=Down.Contains(name) || heldOnConnect.Contains(name);
            return Track(name,SDL_GetGamepadAxis(pad,axis)>=(held?10000:17000));
        }
        internal string Read(GameSirInput gameSir) {
            edge="";
            if(pad!=IntPtr.Zero) {
                var buttons=ControllerBinding.Buttons;
                // Prefer a reported paddle when firmware also sends a face button.
                for(int i=ControllerBinding.StandardButtons;i<buttons.Length;i++) Track(buttons[i],SDL_GetGamepadButton(pad,i)!=0);
                int nextDeferred=0,standard=0;
                for(int i=0;i<ControllerBinding.StandardButtons;i++) {
                    bool pressed=SDL_GetGamepadButton(pad,i)!=0;
                    if(pressed && gameSirProduct!=0 && gameSir!=null && gameSirProduct==gameSir.Product) {
                        int bit=1<<i;
                        if((gameSir.Mirrored&bit)!=0) pressed=false;
                        // SDL and HID can report either edge of an alias a tick
                        // apart. Only defer a new, unconfirmed SDL press once.
                        else if(!baseline && ((gameSir.PhysicalButtons|deferred)&bit)==0 &&
                                !Down.Contains(buttons[i]) && !heldOnConnect.Contains(buttons[i])) {
                            nextDeferred|=bit;
                            pressed=false;
                        }
                    }
                    if(Track(buttons[i],pressed)) standard|=1<<i;
                }
                deferred=nextDeferred;
                if(Trigger("Pad:LT",4)) standard|=ControllerBinding.LeftTrigger;
                if(Trigger("Pad:RT",5)) standard|=ControllerBinding.RightTrigger;
                Standard=standard;
            }
            for(int i=0;i<rawButtons.Length;i++) if(rawButtons[i]!=null) Track(rawButtons[i],SDL_GetJoystickButton(stick,i)!=0);
            for(int i=0;i<hats.GetLength(0);i++) {
                byte mask=SDL_GetJoystickHat(stick,i);
                for(int d=0;d<4;d++) if(hats[i,d]!=null) Track(hats[i,d],(mask&(1<<d))!=0);
            }
            baseline=false;
            return edge;
        }
        public void Dispose() {
            if(pad!=IntPtr.Zero) SDL_CloseGamepad(pad);
            else if(stick!=IntPtr.Zero) SDL_CloseJoystick(stick);
        }
    }
}
}
