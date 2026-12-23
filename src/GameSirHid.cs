using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Minus700K {
    // The G7 Pro 8K cable and receiver share the same vendor report format.
    internal static class GameSirHid {
        internal const ushort Vendor=0x3537, Wired=0x10B7, Wireless=0x10B9;
        static readonly string WiredCollection=Collection(Wired), WirelessCollection=Collection(Wireless);
        const uint DeviceName=0x20000007, PreparsedData=0x20000005;
        const int Success=0x00110000;
        [StructLayout(LayoutKind.Sequential)]
        struct Device { public IntPtr Handle; public uint Type; }
        [DllImport("user32.dll",SetLastError=true)]
        static extern uint GetRawInputDeviceList([Out] Device[] list,ref uint count,uint size);
        [DllImport("user32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
        static extern uint GetRawInputDeviceInfoW(IntPtr device,uint what,IntPtr data,ref uint size);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data,[Out] ushort[] caps);
        [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int kind,IntPtr values,ref ushort count,IntPtr data);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool CancelIoEx(SafeFileHandle file,IntPtr request);

        static string Name(IntPtr device) {
            uint n=0;
            if(GetRawInputDeviceInfoW(device,DeviceName,IntPtr.Zero,ref n)!=0 || n<1) return null;
            IntPtr mem=Marshal.AllocHGlobal(checked((int)n*2));
            try {
                if(GetRawInputDeviceInfoW(device,DeviceName,mem,ref n)==uint.MaxValue) return null;
                return Marshal.PtrToStringUni(mem);
            } finally { Marshal.FreeHGlobal(mem); }
        }

        // HIDP_VALUE_CAPS is 72 bytes. ReportID, BitSize, ReportCount are at 2, 18, 20.
        static bool HasReport(IntPtr data,int kind,ushort count,byte id) {
            if(count==0) return false;
            IntPtr list=Marshal.AllocHGlobal(72*count);
            try {
                if(HidP_GetValueCaps(kind,list,ref count,data)!=Success) return false;
                for(int j=0;j<count;j++) {
                    int pos=j*72;
                    if(Marshal.ReadByte(list,pos+2)==id && Marshal.ReadInt16(list,pos+18)==8 &&
                        Marshal.ReadInt16(list,pos+20)==63) return true;
                }
                return false;
            } finally { Marshal.FreeHGlobal(list); }
        }
        static bool Compatible(IntPtr device) {
            uint length=0;
            if(GetRawInputDeviceInfoW(device,PreparsedData,IntPtr.Zero,ref length)!=0 || length==0) return false;
            IntPtr p=Marshal.AllocHGlobal(checked((int)length));
            try {
                if(GetRawInputDeviceInfoW(device,PreparsedData,p,ref length)==uint.MaxValue) return false;
                ushort[] c=new ushort[32]; // HIDP_CAPS
                return HidP_GetCaps(p,c)==Success && c[1]==0xFFF0 && c[0]==0x40 && c[2]==64 && c[3]==64 &&
                       HasReport(p,0,c[24],0x12) && HasReport(p,1,c[27],0x0F);
            } finally { Marshal.FreeHGlobal(p); }
        }

        static string Collection(ushort product) {
            return String.Format("#VID_{0:X4}&PID_{1:X4}&MI_01&COL04#",Vendor,product);
        }
        static ushort ProductForPath(string path) {
            int first=path==null ? -1 : path.IndexOf('#');
            if(first<0) return 0;
            if(String.Compare(path,first,WiredCollection,0,WiredCollection.Length,StringComparison.OrdinalIgnoreCase)==0) return Wired;
            if(String.Compare(path,first,WirelessCollection,0,WirelessCollection.Length,StringComparison.OrdinalIgnoreCase)==0) return Wireless;
            return 0;
        }
        static IEnumerable<string> CompatiblePaths() {
            uint count=0, size=(uint)Marshal.SizeOf(typeof(Device));
            if(GetRawInputDeviceList(null,ref count,size)!=0) throw new Win32Exception();
            var devices=new Device[count];
            uint actual=GetRawInputDeviceList(devices,ref count,size);
            if(actual==uint.MaxValue) throw new Win32Exception();
            for(int i=0;i<actual;i++) {
                if(devices[i].Type!=2) continue;
                string path=Name(devices[i].Handle);
                if(ProductForPath(path)!=0 && Compatible(devices[i].Handle)) yield return path;
            }
        }
        // The receiver can remain plugged in when the cable is connected.
        static string SelectPath(IEnumerable<string> paths) {
            string wired=null,wireless=null;
            foreach(string path in paths) {
                ushort product=ProductForPath(path);
                if(product==0) continue;
                if((product==Wired ? wired : wireless)!=null)
                    throw new IOException("同じ接続方式の機器を複数検出しました。1台だけ接続してください。");
                if(product==Wired) wired=path;
                else wireless=path;
            }
            if(wired==null && wireless==null) throw new IOException("G7 Pro 8K の有線接続または無線レシーバーを確認してください。");
            return wired??wireless;
        }

        // Only one operation may be outstanding, so cancellation never affects other handles.
        static int Transfer(FileStream file,SafeFileHandle handle,byte[] bytes,bool output,int timeout) {
            IAsyncResult op=output ? file.BeginWrite(bytes,0,64,null,null) : file.BeginRead(bytes,0,64,null,null);
            bool cancelled=false;
            // .NET Framework may still use the wait handle inside EndRead/EndWrite.
            var wait=op.IsCompleted ? null : op.AsyncWaitHandle;
            try {
                if(wait!=null && !wait.WaitOne(timeout)) cancelled=CancelIoEx(handle,IntPtr.Zero);
                if(!output) return file.EndRead(op);
                file.EndWrite(op);
                return 64;
            } catch(OperationCanceledException) { if(!cancelled) throw; }
              catch(IOException ex) { if(!cancelled || (ex.HResult & 65535)!=995) throw; }
            finally { if(wait!=null) wait.Dispose(); }
            if(output) throw new TimeoutException("状態取得の要求がタイムアウトしました。");
            return -1;
        }

        // Report ID is byte 0. Bytes 60 and 63 reflect the physical controls before
        // firmware remapping. Low to high bits in the result are L4, R4, L5, R5.
        internal static int Decode(byte[] report) {
            if(report==null || report.Length!=64 || report[0]!=0x12) return -1;
            return ((report[60]>>3)&3) | ((report[63]&3)<<2);
        }

        // Synchronous worker-thread callback. The packet is reused on the next read.
        internal static void Run(Func<bool> stop,Action<ushort,byte[]> onReport) {
            if(stop()) return;
            string path=SelectPath(CompatiblePaths());
            ushort product=ProductForPath(path);
            using(var handle=CreateFileW(path,0xC0000000,3,IntPtr.Zero,3,0x40000000,IntPtr.Zero)) {
                if(handle.IsInvalid) throw new Win32Exception();
                using(var file=new FileStream(handle,FileAccess.ReadWrite,1,true)) {
                    // Transient live-state request only. No profile, calibration or mode writes.
                    byte[] request=new byte[64], packet=new byte[64];
                    request[0]=0x0F; request[1]=0xF2;
                    var clock=Stopwatch.StartNew();
                    long next=0, last=0;
                    while(!stop()) {
                        long now=clock.ElapsedMilliseconds;
                        if(now-last>3500) throw new IOException("状態レポート 0x12 を受信できません。接続と他の設定ソフトを確認してください。");
                        if(now>=next) {
                            // End this stream before switching, so held controls get a fresh baseline.
                            if(product==Wireless && next!=0 &&
                               !String.Equals(path,SelectPath(CompatiblePaths()),StringComparison.OrdinalIgnoreCase)) return;
                            Transfer(file,handle,request,true,500);
                            if(stop()) return;
                            next=now+1000;
                        }
                        int n=Transfer(file,handle,packet,false,200);
                        if(n==0) throw new EndOfStreamException("コントローラーが切断されました。");
                        if(n!=64 || packet[0]!=0x12) continue;
                        if(stop()) return;
                        last=clock.ElapsedMilliseconds;
                        onReport(product,packet);
                    }
                }
            }
        }
    }
}
