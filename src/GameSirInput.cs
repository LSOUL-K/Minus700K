using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Minus700K {
// Settings and the resident share one HID stream. Each reader has its own
// baseline and pending presses, so one cannot consume the other's input.
internal sealed class GameSirInput : IDisposable {
    static readonly string[] Buttons={"Pad:L4","Pad:R4","Pad:L5","Pad:R5"};
    static readonly object gate=new object();
    static readonly HashSet<GameSirInput> readers=new HashSet<GameSirInput>();
    static Action<Func<bool>,Action<ushort,byte[]>> transport=GameSirHid.Run;
    static Thread worker;
    static ushort product;
    static long lastReport;
    static int physical=-1,mirrored,normal;

    readonly int assigned;
    int blocked,pending,down;
    bool interrupted;
    internal ushort Product { get; private set; }
    internal bool Connected { get { return Product!=0; } }
    internal int Mirrored { get; private set; }
    internal int PhysicalButtons { get; private set; }

    internal static int Bit(string name) {
        int i=Array.IndexOf(Buttons,name);
        return i<0 ? 0 : 1<<i;
    }
    internal GameSirInput(int mask) {
        assigned=mask;
        lock(gate) {
            Expire(Stopwatch.GetTimestamp());
            blocked=physical;
            readers.Add(this);
            if(worker==null) {
                worker=new Thread(Run) { Name="Minus700K G7 Pro 8K", IsBackground=true };
                try { worker.Start(); }
                catch { readers.Remove(this); worker=null; throw; }
            } else Monitor.PulseAll(gate);
        }
    }
    public void Dispose() {
        lock(gate) {
            if(!readers.Remove(this)) return;
            if(readers.Count==0) {
                Reset();
                Monitor.PulseAll(gate);
            }
        }
        down=0; Product=0; Mirrored=0;
    }
    static bool Stopping() { lock(gate) return readers.Count==0; }
    static void Run() {
        for(;;) {
            bool retry=false;
            try { transport(Stopping,Receive); }
            catch(Exception) {
                // The vendor collection can disappear, be busy, or be absent
                // altogether on PCs using SDL paddles. Leave SDL running.
                retry=true;
            }
            lock(gate) {
                Reset();
                if(retry && readers.Count!=0) Monitor.Wait(gate,1200);
                if(readers.Count==0) { worker=null; return; }
            }
        }
    }
    static void Reset() {
        product=0; physical=-1; mirrored=normal=0;
        foreach(var reader in readers) {
            reader.interrupted=true;
            reader.pending=0;
        }
    }
    static void Expire(long now) {
        if(physical>=0 && now-lastReport>Stopwatch.Frequency/3) Reset();
    }
    static void Receive(ushort source,byte[] packet) {
        int next=GameSirHid.Decode(packet);
        if(next<0) return;
        lock(gate) {
            if(readers.Count==0) return;
            long now=Stopwatch.GetTimestamp();
            Expire(now);
            product=source;
            lastReport=now;
            // The two copies of the button fields are 53 bytes apart.
            // Only filter a firmware alias when its physical control is up.
            normal=ButtonMask(packet,53);
            mirrored=next==0 ? 0 : ButtonMask(packet,0) & ~normal;
            if(next==physical) return;
            foreach(var reader in readers) {
                if(physical<0) reader.blocked=next;
                reader.blocked &= next;
                reader.pending |= next & ~physical;
            }
            physical=next;
        }
    }

    // Match the report fields to SDL button indices for duplicate detection.
    // These bits alone cannot trigger any action. SDL supplies all normal input.
    static int ButtonMask(byte[] p,int offset) {
        int face=p[offset+5], other=p[offset+6];
        // X/A/B/Y, LB/RB, View/Menu, stick clicks and Home.
        int mask=((face&0x60)>>5) | ((face&0x10)>>2) | ((face&0x80)>>4);
        mask|=((other&3)<<9) | (other&0x10) | ((other&0xE0)<<1) | ((p[offset+7]&1)<<5);
        if((face&15)<8) mask|=0x7800;
        return mask;
    }

    internal string Poll(HashSet<string> lost) {
        lock(gate) {
            Expire(Stopwatch.GetTimestamp());
            if(interrupted) {
                for(int i=0;i<4;i++) if((down&(1<<i))!=0) lost.Add(Buttons[i]);
                interrupted=false;
            }
            Product=product;
            PhysicalButtons=normal;
            int active=Connected ? physical & ~blocked : 0;
            Mirrored=(active & assigned)!=0 ? mirrored : 0;
            int pressed=pending;
            down=active | pressed;
            pending=0;
            for(int i=0;i<4;i++) if((pressed&(1<<i))!=0) return Buttons[i];
            return "";
        }
    }
    internal bool IsDown(string binding) { return (down & Bit(binding))!=0; }
}
}
