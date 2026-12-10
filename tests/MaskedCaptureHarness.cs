using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Run on an unlocked interactive desktop. Only the fixture's marker colors are
// compared in memory. No images, audio, or questions are saved or transmitted.
internal static class MaskedCaptureHarness {
    const BindingFlags Static=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
    const BindingFlags Instance=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    const uint MonitorOnly=1, Excluded=0x11;
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window,int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,IntPtr unused);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from,uint to,bool attach);
    [DllImport("user32.dll", SetLastError=true)] static extern bool SetWindowDisplayAffinity(IntPtr window,uint value);
    [DllImport("user32.dll", SetLastError=true)] static extern bool GetWindowDisplayAffinity(IntPtr window,out uint value);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    sealed class Overlay : Form {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams {
            get {
                CreateParams parameters=base.CreateParams;
                parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return parameters;
            }
        }
    }
    static void Require(bool condition,string message) {
        if(!condition) throw new InvalidOperationException(message);
    }
    static void Settle() {
        Application.DoEvents();
        Marshal.ThrowExceptionForHR(DwmFlush());
        Thread.Sleep(160);
        Application.DoEvents();
        Marshal.ThrowExceptionForHR(DwmFlush());
    }
    static void SetAffinity(Form form,uint requested) {
        if(!SetWindowDisplayAffinity(form.Handle,requested)) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint actual;
        if(!GetWindowDisplayAffinity(form.Handle,out actual)) throw new Win32Exception(Marshal.GetLastWin32Error());
        Require(actual==requested,"The desktop did not apply the requested display affinity.");
        Settle();
    }
    static void ActivateFixture(Form form) {
        // A background test runner has no foreground input queue of its own.
        // Bind briefly while activating our fixture; release before any capture.
        ShowWindow(form.Handle,5);
        form.Activate();
        if(GetForegroundWindow()!=form.Handle) {
            uint own=GetCurrentThreadId(), foreground=GetWindowThreadProcessId(GetForegroundWindow(),IntPtr.Zero);
            bool joined=foreground!=0 && own!=foreground && AttachThreadInput(own,foreground,true);
            try { SetForegroundWindow(form.Handle); }
            finally { if(joined) AttachThreadInput(own,foreground,false); }
        }
        Settle();
    }
    static void Verify(Assembly app,Form window,Form overlay) {
        Type targetType=app.GetType("Minus700K.CaptureTarget",true), desktopType=app.GetType("Minus700K.DesktopCapture",true);
        MethodInfo current=targetType.GetMethod("Current",Static,null,Type.EmptyTypes,null);
        MethodInfo take=desktopType.GetMethod("Capture",Instance,null,new[]{targetType,typeof(int)},null);
        MethodInfo translate=app.GetType("Minus700K.L10n",true).GetMethod("T",Static);
        string restricted=(string)translate.Invoke(null,new object[]{"messages.Capture.007"});
        string focusChanged=(string)translate.Invoke(null,new object[]{"messages.Capture.006"});

        using(IDisposable desktop=(IDisposable)Activator.CreateInstance(desktopType,true)) {
            Func<Bitmap> capture=delegate {
                for(int attempt=0;attempt<2;attempt++) {
                    if(GetForegroundWindow()!=window.Handle) ActivateFixture(window);
                    Require(GetForegroundWindow()==window.Handle,"The fixture must remain the foreground window.");
                    object target=current.Invoke(null,null);
                    Require((IntPtr)targetType.GetField("Window",Instance).GetValue(target)==window.Handle,"Unexpected capture target.");
                    Require((Rectangle)targetType.GetField("Bounds",Instance).GetValue(target)==window.Bounds,"Unexpected fixture capture bounds.");
                    int width=window.Width;
                    Task<Bitmap> worker=Task.Run(()=>(Bitmap)take.Invoke(desktop,new object[]{target,width}));
                    while(!worker.IsCompleted) { Application.DoEvents(); Thread.Sleep(5); }
                    try { return worker.GetAwaiter().GetResult(); }
                    catch(TargetInvocationException error) {
                        if(attempt!=0 || error.GetBaseException().Message!=focusChanged) throw;
                    }
                }
                throw new InvalidOperationException("Fixture focus did not stabilize.");
            };
            // The window is frameless and unscaled. The overlay covers (60,60)
            // while (20,20) always belongs to the target's exposed background.
            using(Bitmap image=capture()) {
                Color outside=image.GetPixel(20,20),inside=image.GetPixel(60,60);
                Require(outside.B>outside.R+55 && outside.B>outside.G+55,"The ordinary target's blue marker is missing.");
                Require(IsMagenta(inside),"The ordinary overlay's marker is missing.");
            }
            Console.WriteLine("Ordinary overlay and target markers captured.");

            window.BackColor=Color.LimeGreen;
            window.Refresh();
            SetAffinity(overlay,Excluded);
            using(Bitmap image=capture()) {
                Color outside=image.GetPixel(20,20);
                Require(outside.G>outside.B+55 && outside.G>outside.R+55,"The new target frame is missing or stale.");
                Require(!IsMagenta(image.GetPixel(60,60)),"Excluded overlay pixels appeared in the captured image.");
            }
            Console.WriteLine("Updated target captured with excluded overlay pixels absent.");

            overlay.Hide();
            Settle();
            foreach(uint mode in new[]{MonitorOnly,Excluded}) {
                // Warm the same DesktopCapture before each affinity transition.
                using(Bitmap warm=capture()) { Require(warm.Width==window.Width,"Could not warm the desktop capture."); }
                SetAffinity(window,mode);
                try {
                    using(Bitmap unexpected=capture()) { }
                    throw new InvalidOperationException("An explicitly protected target returned an image.");
                } catch(TargetInvocationException error) {
                    Exception cause=error.GetBaseException();
                    Require(cause is InvalidOperationException && cause.Message==restricted,
                        "Expected protected target rejection, received "+cause.GetType().Name+": "+cause.Message);
                }
                SetAffinity(window,0);
                Console.WriteLine("Protected foreground target rejected with display affinity "+mode+".");
            }
        }
    }
    static bool IsMagenta(Color pixel) { return pixel.R>pixel.G+55 && pixel.B>pixel.G+55; }

    [STAThread] static int Main(string[] args) {
        if(args.Length!=2) return 64;
        Console.OutputEncoding=new UTF8Encoding(false);
        try {
            Assembly app=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            string root=Path.GetFullPath(args[1]);
            Directory.CreateDirectory(Path.Combine(root,"runtime"));
            app.GetType("Minus700K.Log",true).GetField("Root",Static).SetValue(null,root);
            using(Form window=new Form())
            using(Form overlay=new Overlay()) {
                Rectangle work=Screen.PrimaryScreen.WorkingArea;
                window.Text="Minus700K capture test";
                window.FormBorderStyle=FormBorderStyle.None;
                window.StartPosition=FormStartPosition.Manual;
                window.Bounds=new Rectangle(work.Left+(work.Width-260)/2,work.Top+(work.Height-160)/2,260,160);
                window.BackColor=Color.RoyalBlue;
                window.Show();
                window.Activate();
                overlay.FormBorderStyle=FormBorderStyle.None;
                overlay.StartPosition=FormStartPosition.Manual;
                overlay.ShowInTaskbar=false;
                overlay.Bounds=new Rectangle(window.Left+44,window.Top+44,32,32);
                overlay.BackColor=Color.Magenta;
                overlay.Show(window);
                ActivateFixture(window);
                Verify(app,window,overlay);
            }
            return 0;
        } catch(Exception error) {
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
    }
}
