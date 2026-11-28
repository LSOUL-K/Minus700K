using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Minus700K {
// Only synthetic stores, signed fixture tokens, and loopback callbacks are used.
internal static class PlanRecoveryDiagnostics {
    static void Check(bool value,string message) { if(!value) throw new Exception("plan recovery test: "+message); }
    static void Wait(Task task) {
        Stopwatch elapsed=Stopwatch.StartNew(); while(!task.IsCompleted && elapsed.ElapsedMilliseconds<5000) Thread.Sleep(10);
        Check(task.IsCompleted,"operation completed within test deadline"); task.GetAwaiter().GetResult();
    }
    static void Canceled(Task task) { try { Wait(task); } catch(OperationCanceledException) { return; } throw new Exception("plan recovery test: expected cancellation"); }
    sealed class Attempt {
        internal readonly TaskCompletionSource<Uri> Opened=new TaskCompletionSource<Uri>();
        internal readonly Task<PlanAccount> Task;
        internal Attempt(ChatGptPlan plan,PlanDiagnostics.Issuer issuer,CancellationToken token) {
            Task=System.Threading.Tasks.Task.Run(()=>plan.SignInCurrent(delegate(Uri uri) {
                var values=PlanHttp.Query(uri.Query); issuer.Nonce=values["nonce"]; issuer.Challenge=values["code_challenge"]; issuer.Redirect=values["redirect_uri"]; Opened.SetResult(uri);
            },token));
        }
        internal Uri Authorization { get { Wait(Opened.Task); return Opened.Task.Result; } }
    }
    static int Reply(Uri authorization,string clientId,string stateOverride=null,Action<HttpWebResponse> inspect=null,string code="fixture-code") {
        var values=PlanHttp.Query(authorization.Query);
        string callback=values["redirect_uri"]+"?"+PlanHttp.Form(new Dictionary<string,string> { {"code",code},{"client_id",clientId},{"state",stateOverride??values["state"]} });
        Check(new Uri(callback).Host=="127.0.0.1","only loopback test requests");
        HttpWebRequest request=(HttpWebRequest)WebRequest.Create(callback); request.Proxy=null; request.Timeout=2000; request.AllowAutoRedirect=false; request.KeepAlive=false;
        HttpWebResponse response;
        try { response=(HttpWebResponse)request.GetResponse(); }
        catch(WebException e) { if(e.Response==null) return 0; response=(HttpWebResponse)e.Response; }
        using(response) { if(inspect!=null) inspect(response); return (int)response.StatusCode; }
    }
    static Uri Reauthorize(Uri first,string issued,PlanDiagnostics.Issuer issuer) {
        Uri next=null;
        int status=Reply(first,issued,null,r=> { if(r.Headers["Location"]!=null) next=new Uri(r.Headers["Location"]); },"fixture-rejected-code");
        Check(status==303 && next!=null && next.GetLeftPart(UriPartial.Path)==PlanHttp.Issuer+"/api/accounts/authorize","invalid_grant redirects to fresh authorization");
        var old=PlanHttp.Query(first.Query); var fresh=PlanHttp.Query(next.Query);
        Check(fresh["client_id"]==issued && fresh["redirect_uri"]==old["redirect_uri"] && fresh["ext_agent_host_id"]==old["ext_agent_host_id"],"recovery stays on the newly issued registration and current listener");
        Check(fresh["state"]!=old["state"] && fresh["nonce"]!=old["nonce"] && fresh["code_challenge"]!=old["code_challenge"],"new state nonce and PKCE for recovery");
        Check(Reply(first,issued)==400,"callback from rejected authorization cannot complete recovery");
        issuer.Nonce=fresh["nonce"]; issuer.Challenge=fresh["code_challenge"]; issuer.Redirect=fresh["redirect_uri"]; return next;
    }
    static void Pump(Func<bool> done) {
        Stopwatch elapsed=Stopwatch.StartNew(); while(!done() && elapsed.ElapsedMilliseconds<5000) { Application.DoEvents(); Thread.Sleep(10); }
        Check(done(),"UI operation completed within test deadline");
    }
    static void Invoke(PlanConnectionPanel panel,string method) { typeof(PlanConnectionPanel).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic).Invoke(panel,null); }
    static IEnumerable<Control> Descendants(Control parent) { foreach(Control child in parent.Controls) { yield return child; foreach(Control nested in Descendants(child)) yield return nested; } }
    static void ChooseNewAccount(PlanConnectionPanel panel) {
        Descendants(panel).OfType<Button>().Single(b=>b.Visible && b.Text==L10n.T("ui.connection.signInDifferent")).PerformClick();
        Descendants(panel).OfType<Button>().Single(b=>b.Visible && b.Text==L10n.T("ui.connection.signInNew")).PerformClick();
    }
    static void CheckAccountDisplay(PlanConnectionPanel panel,string email,string statusKey,bool expectSwitch) {
        bool signedIn=!string.IsNullOrEmpty(email);
        var controls=Descendants(panel).ToArray();
        bool canSwitch=controls.OfType<Button>().Any(b=>b.Text==L10n.T("ui.connection.signInDifferent") && b.Visible);
        Check(canSwitch==expectSwitch,"account switch visibility for "+statusKey);
        string status=L10n.T(statusKey);
        string expected=signedIn?L10n.F("ui.connection.accountStatus",email,status):status;
        Check(controls.OfType<Label>().Any(label=>label.Visible && label.Text==expected),"account label for "+statusKey);
    }
    internal static void Run(string directory,Dictionary<string,object> report) {
        string fixture=Path.Combine(directory,"recovery"); var store=new PlanStore(fixture);
        using(var issuer=new PlanDiagnostics.Issuer()) {
            Action<string> afterResponse=null;
            Func<string,string,string,string,CancellationToken,object> transport=(url,method,body,bearer,token)=> {
                object response=issuer.Request(url,method,body,bearer,token); if(afterResponse!=null) afterResponse(url);
                return JsonData.Serializer().DeserializeObject(JsonData.Serializer().Serialize(response));
            };
            var plan=new ChatGptPlan(store,transport);
            var saved=new PlanAccount { ClientId="retained",Subject="retained-subject",AccessToken="fixture-old",Scopes=issuer.Scope };
            var pending=new PlanAccount { ClientId="pending" };
            var selection=new PlanState { Accounts=new List<PlanAccount>{saved,pending} };
            Check(ChatGptPlan.LoginAccount(selection)==pending,"no active account reuses pending registration"); selection.ActiveClientId=saved.ClientId;
            Check(ChatGptPlan.LoginAccount(selection)==saved && !ChatGptPlan.NeedsConsent(saved),"active registration wins without forced consent");
            saved.Scopes="openid profile"; Check(ChatGptPlan.NeedsConsent(saved),"signed-in missing permission requests consent"); saved.ClearTokens(); Check(!ChatGptPlan.NeedsConsent(saved),"signed-out recovery is ordinary sign-in");
            Uri abandoned;
            using(var cancel=new CancellationTokenSource()) {
                var attempt=new Attempt(plan,issuer,cancel.Token); abandoned=attempt.Authorization; cancel.Cancel(); Canceled(attempt.Task);
                Check(Reply(abandoned,issuer.Client)==0 && store.Read().Active==null,"cancel stops listener without activating credentials");
            }
            var retry=new Attempt(plan,issuer,CancellationToken.None); Uri retryUri=retry.Authorization;
            var oldQuery=PlanHttp.Query(abandoned.Query); var newQuery=PlanHttp.Query(retryUri.Query);
            Check(newQuery["state"]!=oldQuery["state"] && newQuery["nonce"]!=oldQuery["nonce"] && newQuery["code_challenge"]!=oldQuery["code_challenge"],"retry regenerates state nonce and PKCE");
            int exchanges=issuer.Exchanges;
            Check(Reply(retryUri,issuer.Client,oldQuery["state"])==400 && issuer.Exchanges==exchanges,"old callback state cannot exchange or activate credentials");
            Check(Reply(retryUri,issuer.Client)==200,"new callback succeeds after stale callback rejection"); Wait(retry.Task);
            Check(store.Read().Active.Connected,"retry succeeds with a fresh cancellation lifetime");
            using(var cancel=new CancellationTokenSource()) {
                byte[] before=File.ReadAllBytes(Path.Combine(fixture,"chatgpt.dat"));
                afterResponse=url=> { if(url.EndsWith("/jwks.json")) cancel.Cancel(); };
                var attempt=new Attempt(plan,issuer,cancel.Token); Uri authorization=attempt.Authorization;
                Check(PlanHttp.Query(authorization.Query)["client_id"]==issuer.Client && !PlanHttp.Query(authorization.Query).ContainsKey("prompt"),"ordinary login reuses active client without consent prompt");
                Reply(authorization,issuer.Client); Canceled(attempt.Task); afterResponse=null;
                Check(before.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture,"chatgpt.dat"))),"cancel after token verification cannot commit credentials");
            }
            using(var cancel=new CancellationTokenSource()) {
                var attempt=new Attempt(plan,issuer,cancel.Token); Uri authorization=attempt.Authorization; Uri endpoint=new Uri(PlanHttp.Query(authorization.Query)["redirect_uri"]);
                using(var partial=new TcpClient()) {
                    partial.Connect(IPAddress.Loopback,endpoint.Port); byte[] bytes=Encoding.ASCII.GetBytes("GET /auth/callback?code=partial HTTP/1.1\r\n"); partial.GetStream().Write(bytes,0,bytes.Length);
                    Thread.Sleep(80); Stopwatch elapsed=Stopwatch.StartNew(); cancel.Cancel(); Canceled(attempt.Task); Check(elapsed.ElapsedMilliseconds<1500,"cancel interrupts a partial callback request");
                }
            }
            var timeout=new Attempt(new ChatGptPlan(store,transport,100),issuer,CancellationToken.None); Uri timeoutUri=timeout.Authorization;
            try { Wait(timeout.Task); throw new Exception("plan recovery test: expected timeout"); } catch(PlanException e) { Check(e.Code=="login_timeout","bounded timeout remains retryable"); }
            Check(Reply(timeoutUri,issuer.Client)==0,"timeout closes old callback listener");
            store.Locked(delegate { var state=store.ReadUnlocked(); state.Active.Scopes="openid profile resource.invoke"; state.Accounts.Add(new PlanAccount { ClientId="older-client",Subject="older-subject",Model="kept-model" }); store.SaveUnlocked(state); return true; });
            using(var panel=new PlanConnectionPanel(new Settings(),false,plan,store))
                CheckAccountDisplay(panel,store.Read().Active.Email,"ui.connection.permissionNeeded",true);
            var consent=new Attempt(plan,issuer,CancellationToken.None); Uri consentUri=consent.Authorization;
            var consentQuery=PlanHttp.Query(consentUri.Query); Check(consentQuery["client_id"]==issuer.Client && consentQuery["prompt"]=="consent","missing permission recovery reuses issued client with consent");
            Check(Reply(consentUri,issuer.Client)==200,"consent retry callback"); Wait(consent.Task);
            Check(store.Read().Accounts.Count==2 && store.Read().Accounts.Any(a=>a.ClientId=="older-client" && a.Model=="kept-model"),"single-account UI preserves other stored accounts and preferences");
            // UI lifecycle: wait before mutation, cancel/retry controls, and a closing
            // panel still signal completion so runtime input is never left blocked.
            int opened=0,changing=0,updated=0; var busyStates=new List<bool>();
            using(var panel=new PlanConnectionPanel(new Settings(),false,plan,store,u=>Interlocked.Increment(ref opened))) {
                if(SynchronizationContext.Current==null) SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                panel.ConnectionChanging+=delegate { changing++; }; panel.ConnectionUpdated+=delegate { updated++; }; panel.BusyStateChanged+=delegate { busyStates.Add(panel.IsBusy); };
                var modelPicker=Descendants(panel).OfType<ComboBox>().Single(); int modelIndex=modelPicker.Items.Add(new PlanModel { Slug="fixture-model",Name="Fixture model" }); modelPicker.SelectedIndex=modelIndex;
                Check(panel.HasModelChanges && store.Read().Active.Model!="fixture-model","choosing a model only changes the unsaved draft");
                panel.ApplyModelSelection(null); panel.AcceptModelSelection();
                Check(updated==0 && changing==0 && !panel.HasModelChanges && store.Read().Active.Model=="fixture-model","shared model save affects the next request without account transition events");
                panel.BeforeConnectionChange=async token=> { await Task.Delay(Timeout.Infinite,token); };
                Invoke(panel,"BeginLogin"); Check(panel.IsBusy && changing==1 && opened==0,"auth waits for runtime quiescence before browser or store mutations");
                var buttons=Descendants(panel).OfType<Button>().ToArray();
                Check(buttons.Any(b=>b.Text=="ログインを中止" && b.Enabled) && buttons.Any(b=>b.Text=="ログインをやり直す" && b.Enabled) && buttons.Any(b=>b.Text.StartsWith("Manage usage") && b.Enabled),"cancel retry and usage remain available during login");
                Check(!buttons.Any(b=>b.Text=="このアカウントを使用" || b.Text=="プランの利用を許可") && Descendants(panel).OfType<ComboBox>().Count()==1,"single account display has no duplicate consent or account picker");
                Invoke(panel,"CancelLogin"); Pump(()=>!panel.IsBusy); Check(opened==0 && updated==0,"cancel during quiescence keeps credentials and emits no update");
                panel.BeforeConnectionChange=null; Invoke(panel,"BeginLogin"); Pump(()=>opened==1);
                int restartStateStart=busyStates.Count; Invoke(panel,"RetryLogin"); Pump(()=>opened==2); Check(panel.IsBusy,"restart remains busy after new browser starts");
                Check(busyStates.Skip(restartStateStart).All(v=>v),"restart never releases runtime busy gate between attempts");
                panel.Dispose(); Pump(()=>!panel.IsBusy); Check(busyStates.Last()==false && updated==0,"dispose cancels login and releases runtime busy gate after completion");
            }
            var committedBrowser=new TaskCompletionSource<Uri>(); int committedUpdates=0; bool committedBusy=true;
            using(var panel=new PlanConnectionPanel(new Settings(),false,plan,store,uri=> {
                var query=PlanHttp.Query(uri.Query); issuer.Nonce=query["nonce"]; issuer.Challenge=query["code_challenge"]; issuer.Redirect=query["redirect_uri"]; committedBrowser.SetResult(uri);
            })) {
                panel.ConnectionUpdated+=delegate { committedUpdates++; }; panel.BusyStateChanged+=delegate { committedBusy=panel.IsBusy; };
                Invoke(panel,"BeginLogin"); Wait(committedBrowser.Task);
                Check(Reply(committedBrowser.Task.Result,issuer.Client)==200,"fixture login committed before UI cancellation");
                panel.Dispose(); Pump(()=>!panel.IsBusy);
                Check(committedUpdates==1 && !committedBusy,"committed credentials publish update even after panel disposal or cancellation");
            }
            var pendingStore=new PlanStore(Path.Combine(directory,"pending-recovery"));
            using(var panel=new PlanConnectionPanel(new Settings(),store:pendingStore))
                CheckAccountDisplay(panel,null,"ui.connection.disconnected",false);
            pendingStore.Locked(delegate { pendingStore.SaveUnlocked(new PlanState { Accounts=new List<PlanAccount> {new PlanAccount { ClientId=issuer.Client }} }); return true; });
            using(var panel=new PlanConnectionPanel(new Settings(),store:pendingStore))
                CheckAccountDisplay(panel,null,"ui.connection.disconnected",false);
            var resumePending=new Attempt(new ChatGptPlan(pendingStore,transport),issuer,CancellationToken.None); Uri pendingUri=resumePending.Authorization;
            Check(PlanHttp.Query(pendingUri.Query)["client_id"]==issuer.Client && !PlanHttp.Query(pendingUri.Query).ContainsKey("prompt"),"interrupted registration resumes issued client without forced consent");
            Check(Reply(pendingUri,issuer.Client)==200,"pending registration callback succeeds"); Wait(resumePending.Task);
            Check(pendingStore.Read().Accounts.Count==1 && pendingStore.Read().Active.Connected,"pending recovery never creates a second registration");
            store.Locked(delegate { var state=store.ReadUnlocked(); state.Accounts.Add(pending); store.SaveUnlocked(state); return true; });
            PlanAccount original=store.Read().Active;
            PlanState beforeSignOut;
            var authorizations=new List<Uri>();
            Action<Uri> captureAuthorization=uri=> {
                var query=PlanHttp.Query(uri.Query);
                issuer.Nonce=query["nonce"]; issuer.Challenge=query["code_challenge"]; issuer.Redirect=query["redirect_uri"];
                lock(authorizations) authorizations.Add(uri);
            };
            using(var panel=new PlanConnectionPanel(new Settings(),false,plan,store,captureAuthorization)) {
                var picker=Descendants(panel).OfType<ComboBox>().Single();
                picker.SelectedIndex=0; // Leave a pending change to Automatic while switching.
                ChooseNewAccount(panel); Pump(()=> { lock(authorizations) return authorizations.Count==1; });
                Invoke(panel,"RetryLogin"); Pump(()=> { lock(authorizations) return authorizations.Count==2; });
                foreach(Uri uri in authorizations) {
                    var query=PlanHttp.Query(uri.Query);
                    Check(query["client_id"]=="dynamic_agent_client" && query["ext_agent_host_id"]==store.Read().HostId &&
                        !query.ContainsKey("login_hint") && !query.ContainsKey("id_token_hint"),"switch and retry start new registration without previous identity hints");
                }
                Invoke(panel,"CancelLogin"); Pump(()=>!panel.IsBusy);
                Check(store.Read().Active.Key==original.Key && store.Read().Active.Connected && panel.HasModelChanges,"cancel keeps the original connection and model draft");
                ChooseNewAccount(panel); Pump(()=> { lock(authorizations) return authorizations.Count==3; });
                issuer.Client="switch-client"; issuer.Subject="switch-subject"; issuer.Failure="network_error";
                Check(Reply(authorizations[2],issuer.Client)==400,"failed exchange during switch"); Pump(()=>!panel.IsBusy);
                Check(store.Read().Active.Key==original.Key && store.Read().Active.Model==original.Model && panel.HasModelChanges,"failed switch preserves account and model preference");
                issuer.Failure="invalid_grant"; ChooseNewAccount(panel); Pump(()=> { lock(authorizations) return authorizations.Count==4; });
                Uri recovery=Reauthorize(authorizations[3],issuer.Client,issuer);
                string failurePage="";
                Check(Reply(recovery,null,null,r=> { using(var reader=new StreamReader(r.GetResponseStream())) failurePage=reader.ReadToEnd(); })==400 &&
                    failurePage.Contains("invalid_grant"),"second rejection ends the attempt and identifies the error");
                Pump(()=>!panel.IsBusy); Check(store.Read().Active.Key==original.Key && panel.HasModelChanges,"repeated rejection leaves original account and preferences active");
                ChooseNewAccount(panel); Pump(()=> { lock(authorizations) return authorizations.Count==5; });
                recovery=Reauthorize(authorizations[4],issuer.Client,issuer);
                Invoke(panel,"CancelLogin"); Pump(()=>!panel.IsBusy);
                Check(Reply(recovery,null)==0 && store.Read().Active.Key==original.Key,"cancel closes the recovery listener and preserves the original account");
                ChooseNewAccount(panel); Pump(()=> { lock(authorizations) return authorizations.Count==6; });
                recovery=Reauthorize(authorizations[5],issuer.Client,issuer); issuer.Failure="";
                Check(Reply(recovery,null)==200,"fresh code switches account even when reauthorization omits client_id"); Pump(()=>!panel.IsBusy);
                var switched=store.Read().Active;
                Check(switched.Connected && switched.Subject==issuer.Subject && switched.ClientId==issuer.Client && switched.Model=="fixture-model","verified new account inherits the saved model");
                Check(panel.HasModelChanges && ((PlanModel)picker.SelectedItem).Slug=="","unsaved model selection is still a draft after switching");
                panel.ApplyModelSelection(null); panel.AcceptModelSelection();
                Check(store.Read().Active.Model=="" && store.Read().Accounts.Single(a=>a.Key==original.Key).Model==original.Model,"saving the carried draft targets the new account");
                CheckAccountDisplay(panel,switched.Email,"ui.connection.connected",true);
                beforeSignOut=store.Read();
                Descendants(panel).OfType<Button>().Single(b=>b.Text==L10n.T("ui.connection.signOut")).PerformClick();
                Pump(()=>!panel.IsBusy);
                PlanAccount afterSignOut=store.Read().Active;
                Check(afterSignOut!=null && afterSignOut.Key==switched.Key && afterSignOut.AccessToken.Length==0 &&
                    afterSignOut.RefreshToken.Length==0 && afterSignOut.IdToken.Length==0,"sign-out retains registration and clears all tokens");
                CheckAccountDisplay(panel,null,"ui.connection.disconnected",true);
                Check(!Descendants(panel).OfType<Label>().Any(label=>label.Visible && label.Text.Contains(switched.Email)),"sign-out hides the previous account email");
            }
            using(var reopened=new PlanConnectionPanel(new Settings(),false,plan,store,captureAuthorization)) {
                CheckAccountDisplay(reopened,null,"ui.connection.disconnected",true);
                var buttons=Descendants(reopened).OfType<Button>().ToArray();
                buttons.Single(b=>b.Text=="Continue with ChatGPT").PerformClick();
                Pump(()=> { lock(authorizations) return authorizations.Count==7; });
                var returning=PlanHttp.Query(authorizations[6].Query);
                Check(returning["client_id"]==beforeSignOut.ActiveClientId && returning["ext_agent_host_id"]==beforeSignOut.HostId &&
                    !returning.ContainsKey("agent_name_hint") && !returning.ContainsKey("id_token_hint"),"Continue after sign-out reuses the client and host without old tokens");
                Check(Reply(authorizations[6],null)==200,"returning callback can omit the already selected client ID"); Pump(()=>!reopened.IsBusy);
                var resumed=store.Read();
                Check(resumed.Active.Connected && resumed.Active.Key==beforeSignOut.Active.Key && resumed.Accounts.Count==beforeSignOut.Accounts.Count,
                    "same-account sign-in preserves identity and registration count");
                buttons.Single(b=>b.Text==L10n.T("ui.connection.signOut")).PerformClick(); Pump(()=>!reopened.IsBusy);
                ChooseNewAccount(reopened);
                Pump(()=> { lock(authorizations) return authorizations.Count==8; });
                var different=PlanHttp.Query(authorizations[7].Query);
                Check(different["client_id"]=="dynamic_agent_client" && different["ext_agent_host_id"]==beforeSignOut.HostId &&
                    !different.ContainsKey("login_hint") && !different.ContainsKey("id_token_hint"),"explicit switch after sign-out starts a separate registration");
                issuer.Client="new-client-after-sign-out"; issuer.Subject="new-subject-after-sign-out";
                Check(Reply(authorizations[7],issuer.Client)==200,"different-account callback succeeds after sign-out"); Pump(()=>!reopened.IsBusy);
                var changed=store.Read();
                Check(changed.Active.Connected && changed.Active.ClientId==issuer.Client && changed.Active.Subject==issuer.Subject &&
                    changed.Accounts.Count==beforeSignOut.Accounts.Count+1 && !changed.Accounts.Single(a=>a.Key==resumed.Active.Key).SignedIn,
                    "explicit switch activates the verified new account and keeps the previous one signed out");

                Button switchAccount=buttons.Single(b=>b.Text==L10n.T("ui.connection.signInDifferent"));
                switchAccount.PerformClick();
                var choices=Descendants(reopened).OfType<Button>().Where(b=>b.Visible && b.Tag is string && changed.Accounts.Any(a=>a.ClientId==(string)b.Tag)).ToArray();
                Check(choices.Select(b=>(string)b.Tag).OrderBy(id=>id).SequenceEqual(changed.Accounts.Where(a=>a.Subject.Length>0).Select(a=>a.ClientId).OrderBy(id=>id)),
                    "picker lists exactly the verified registrations including signed-out accounts");
                Check(original.Email==resumed.Active.Email && resumed.Active.Email==changed.Active.Email && choices.Select(b=>b.Text).Distinct().Count()==choices.Length,
                    "registrations sharing an email have distinguishable labels");
                switchAccount.PerformClick();
                Check(!reopened.IsBusy && !Descendants(reopened).OfType<Button>().Any(b=>b.Visible && object.Equals(b.Tag,resumed.ActiveClientId)) && authorizations.Count==8,
                    "closing the account picker does not launch a browser or start sign-in");

                Action selectSaved=delegate {
                    switchAccount.PerformClick();
                    Descendants(reopened).OfType<Button>().Single(b=>b.Visible && object.Equals(b.Tag,resumed.ActiveClientId)).PerformClick();
                };
                selectSaved(); Pump(()=> { lock(authorizations) return authorizations.Count==9; });
                Invoke(reopened,"RetryLogin"); Pump(()=> { lock(authorizations) return authorizations.Count==10; });
                foreach(Uri authorization in authorizations.Skip(8)) {
                    var query=PlanHttp.Query(authorization.Query);
                    Check(query["client_id"]==resumed.ActiveClientId && query["ext_agent_host_id"]==beforeSignOut.HostId &&
                        !query.ContainsKey("agent_name_hint") && !query.ContainsKey("id_token_hint"),"saved-account selection and retry reuse its registration after sign-out");
                }
                issuer.Client=resumed.ActiveClientId; issuer.Subject=changed.Active.Subject;
                Check(Reply(authorizations[9],null)==400,"the same email on another identity cannot replace the selected registration"); Pump(()=>!reopened.IsBusy);
                Check(store.Read().Active.Key==changed.Active.Key && store.Read().Accounts.Count==changed.Accounts.Count,"failed saved-account sign-in preserves the active account and registration count");
                selectSaved(); Pump(()=> { lock(authorizations) return authorizations.Count==11; });
                issuer.Subject=resumed.Active.Subject;
                Check(Reply(authorizations[10],null)==200,"previously used account can sign in with its existing registration"); Pump(()=>!reopened.IsBusy);
                var restored=store.Read();
                Check(restored.Active.Connected && restored.Active.Key==resumed.Active.Key && restored.HostId==changed.HostId &&
                    restored.Accounts.Count==changed.Accounts.Count && restored.Accounts.Single(a=>a.Key==original.Key).Model==original.Model,
                    "switching back restores the selected account without adding a registration or changing a same-email account");
            }
            report["accountDisplayChecks"]="empty and pending registrations / signed in without plan permission / connected / signed out / same-account registration reuse after reopening / explicit switch after sign-out";
            report["switchAccountChecks"]="explicit new registration / saved account round trip without registration growth / unique same-email choices / pending registrations excluded / picker dismissal / saved selection retained on retry / wrong subject rejected / canceled and failed switches / bounded invalid_grant recovery / saved model and pending selection";
            report["recoveryChecks"]="single active/pending registration / conditional consent / cancel listener and partial callback / fresh retry state nonce PKCE / stale callback rejection / timeout cleanup / cancellation before credential commit / retained prior accounts / quiescence before auth / responsive login controls / disposal completion notification / committed-cancel race notification / pending registration recovery";
        }
    }
}
}
