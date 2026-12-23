using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Forms;

namespace Minus700K {
internal sealed class ActionBinding {
    readonly Hotkey keyboard;
    readonly string button;
    readonly int remappedKey;
    internal ActionBinding(string shortcut,string button) {
        keyboard=Hotkey.Parse(shortcut); this.button=button;
        remappedKey=ControllerBinding.KeyCode(button);
    }
    internal bool IsDown(Func<int,bool> keyState,ControllerInput controller) {
        if(keyboard.IsDown(keyState)) return true;
        if(remappedKey!=0) return keyState(remappedKey);
        return controller!=null && controller.IsDown(button);
    }
    internal bool Disconnected(ControllerInput controller) {
        return controller!=null && controller.Disconnected(button);
    }
}

// Stored names are independent of the display language and connection order.
internal static class ControllerBinding {
    // SDL_GamepadButton order, including the non-contiguous extra buttons.
    internal static readonly string[] Buttons={
        "Pad:A","Pad:B","Pad:X","Pad:Y","Pad:Back","Pad:Guide","Pad:Start",
        "Pad:L3","Pad:R3","Pad:LB","Pad:RB","Pad:Up","Pad:Down","Pad:Left","Pad:Right",
        "Pad:Extra1","Pad:R4","Pad:L4","Pad:R5","Pad:L5","Pad:Touchpad",
        "Pad:Extra2","Pad:Extra3","Pad:Extra4","Pad:Extra5","Pad:Extra6"
    };
    internal static readonly string[] Directions={"Up","Right","Down","Left"};
    // The first 15 SDL buttons and the two analog triggers are the only
    // controls eligible for chords. Stable bit order also fixes display order.
    internal const int StandardButtons=15;
    internal const int LeftTrigger=1<<StandardButtons, RightTrigger=LeftTrigger<<1;
    internal static int StandardBit(string name) {
        if(name=="Pad:LT") return LeftTrigger;
        if(name=="Pad:RT") return RightTrigger;
        int index=Array.IndexOf(Buttons,name,0,StandardButtons);
        return index<0?0:1<<index;
    }
    internal static int StandardMask(string binding) {
        if(string.IsNullOrEmpty(binding) || binding.Length>256) return 0;
        if(binding.IndexOf('+')<0) return StandardBit(binding);
        int mask=0;
        foreach(string name in binding.Split('+')) {
            int bit=StandardBit(name);
            if(bit==0 || (mask&bit)!=0) return 0;
            mask|=bit;
        }
        return mask;
    }
    internal static string FromMask(int mask) {
        var keys=new List<string>();
        for(int i=0;i<StandardButtons;i++) if((mask&(1<<i))!=0) keys.Add(Buttons[i]);
        if((mask&LeftTrigger)!=0) keys.Add("Pad:LT");
        if((mask&RightTrigger)!=0) keys.Add("Pad:RT");
        return string.Join("+",keys);
    }
    internal static string Button(int index) { return "Button:"+(index+1).ToString(CultureInfo.InvariantCulture); }
    internal static string Hat(int index,int direction) { return "Hat:"+(index+1).ToString(CultureInfo.InvariantCulture)+":"+Directions[direction]; }
    internal static string FunctionKey(int code) { return "Key:"+((Keys)code).ToString(); }
    internal static int KeyCode(string binding) {
        if(binding==null || (binding.Length!=6 && binding.Length!=7) || !binding.StartsWith("Key:F",StringComparison.Ordinal) || binding[5]=='0') return 0;
        int number;
        if(!int.TryParse(binding.Substring(5),NumberStyles.None,CultureInfo.InvariantCulture,out number) || number<1 || number>24) return 0;
        return (int)Keys.F1+number-1;
    }
    static bool ValidSingle(string binding) {
        if(string.IsNullOrEmpty(binding) || binding.Length>24) return false;
        if(Array.IndexOf(Buttons,binding)>=0 || binding=="Pad:LT" || binding=="Pad:RT" || KeyCode(binding)!=0) return true;
        string[] parts=binding.Split(':'); int number;
        if(parts.Length<2 || !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out number) || number<1 || number>65535) return false;
        if(parts[0]=="Button") return binding==Button(number-1);
        if(parts[0]!="Hat" || parts.Length!=3) return false;
        int direction=Array.IndexOf(Directions,parts[2]);
        return direction>=0 && binding==Hat(number-1,direction);
    }
    internal static void Validate(Settings value,Localizer locale,params int[] shortcuts) {
        var bindings=new[]{value.PushToTalkButton,value.CancelButton,value.ReplayButton};
        var masks=new int[bindings.Length];
        for(int i=0;i<bindings.Length;i++) {
            string binding=bindings[i];
            if(binding=="") continue;
            int mask=masks[i]=StandardMask(binding);
            if(mask!=0) bindings[i]=FromMask(mask);
            else if(!ValidSingle(binding)) throw new ArgumentException(locale.Text("errors.settings.controllerInvalid"));
            if(Array.IndexOf(shortcuts,KeyCode(binding))>=0)
                throw new ArgumentException(locale.Text("errors.settings.controllerConflict"));
            for(int j=0;j<i;j++) {
                if(bindings[i]==bindings[j]) throw new ArgumentException(locale.Text("errors.settings.controllerConflict"));
                // A subset would always activate a second action when the
                // larger combination completes. A shared modifier is fine.
                int common=mask & masks[j];
                if(common!=0 && (common==mask || common==masks[j]))
                    throw new ArgumentException(locale.Text("errors.settings.controllerOverlap"));
            }
        }
        value.PushToTalkButton=bindings[0]; value.CancelButton=bindings[1]; value.ReplayButton=bindings[2];
    }
    internal static string Label(string binding) {
        if(string.IsNullOrEmpty(binding)) return L10n.T("ui.controller.assign");
        if(binding.IndexOf('+')>=0) {
            int mask=StandardMask(binding);
            if(mask==0) return L10n.T("ui.controller.invalid");
            string[] names=FromMask(mask).Split('+');
            for(int i=0;i<names.Length;i++) {
                string name=names[i].Substring(4);
                names[i]=Array.IndexOf(Directions,name)>=0 ? Arrow(name) : name;
            }
            return string.Join(" + ",names);
        }
        if(!ValidSingle(binding)) return L10n.T("ui.controller.invalid");
        string[] parts=binding.Split(':');
        if(parts[0]=="Key") return L10n.F("ui.controller.key",parts[1]);
        if(parts[0]=="Button") return L10n.F("ui.controller.number",parts[1]);
        if(parts[0]=="Hat") return L10n.F("ui.controller.hat",parts[1],Arrow(parts[2]));
        if(Array.IndexOf(Directions,parts[1])>=0) return L10n.F("ui.controller.dpad",Arrow(parts[1]));
        if(parts[1].StartsWith("Extra",StringComparison.Ordinal)) return L10n.F("ui.controller.extra",parts[1].Substring(5));
        switch(parts[1]) {
            case "A": return "A  /  ×";
            case "B": return "B  /  ○";
            case "X": return "X  /  □";
            case "Y": return "Y  /  △";
            case "L4": case "R4": return L10n.F("ui.controller.paddle",parts[1]);
            case "L5": case "R5": return L10n.F("ui.controller.extra",parts[1]);
            default: return parts[1];
        }
    }
    static string Arrow(string direction) { return new[]{"↑","→","↓","←"}[Array.IndexOf(Directions,direction)]; }
}
}
