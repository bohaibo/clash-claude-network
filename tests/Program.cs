using NetworkManager.Core;
using System.Text;

if (args is ["--credential-fixture"]) return CredentialChecks.Run();
if (args is ["--private-fixture"])
{
    const string password="sample password 🔒";
    var groups=NetworkManager.Core.Maintenance.PrivateSync.Open(Console.In.ReadToEnd(),password);
    if(groups.Single().Name!="样例") return 1;
    Console.Write(NetworkManager.Core.Maintenance.PrivateSync.Seal(groups,password,password));
    return 0;
}
if (args is ["--audit-fixtures"]) {await AuditChecks.Run();return 0;}
if (args is ["--fault-fixture" or "--watch-fixture",_,_])return await AuditChecks.Worker(args);
if (args is ["--maintenance"]) { await MaintenanceChecks.Run(); return 0; }
if (args is ["--config"]) { await ConfigurationChecks.Run(); return 0; }
if (args is ["--integration"]) { await IntegrationChecks.Run(); return 0; }
if (args.Length>0) return await RecoveryChecks.Child(args);
int count = 0;
void Assert(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
    count++;
}
bool Rejects<T>(Action action) where T : Exception
{
    try { action(); return false; } catch (T) { return true; } catch (UnauthorizedAccessException) when (typeof(T) == typeof(IOException)) { return true; }
}

var root = Path.Combine(Directory.GetCurrentDirectory(), ".local", "tests", Guid.NewGuid().ToString("N"));
var store = new LocalStore(root);
Assert(Catalog.Load().Count == 149, "A05 catalog");
int attempts=0;
var backoff=new List<int>();
AtomicReplacement.Retry(()=>{if(++attempts<3)throw new UnauthorizedAccessException();},backoff.Add);
Assert(attempts==3 && backoff.SequenceEqual([50,100]), "B08 transient retry");
attempts=0;backoff.Clear();
Assert(Rejects<IOException>(()=>AtomicReplacement.Retry(()=>{attempts++;throw new IOException("locked",unchecked((int)0x80070020));},backoff.Add))
    && attempts==5 && backoff.SequenceEqual([50,100,200,400]),"B08 permanent failure five attempts");
attempts=0;
Assert(Rejects<FileNotFoundException>(()=>AtomicReplacement.Retry(()=>{attempts++;throw new FileNotFoundException();})) && attempts==1,"B08 unrelated error once");
bool live = NetworkManager.Core.Integration.HostProtocol.Live;
Assert(live == (Environment.GetEnvironmentVariable("NM_EXPECT_LIVE") == "1"), "B01 requested build mode");
Assert(Gate.Menu.Length == 5 && Enumerable.Range(1,5).All(i => Gate.MenuResponse(i.ToString()).Contains(live ? "需要确认" : "未执行")), live ? "A01 confirmation required" : "A01 disabled actions");
Assert(Gate.MenuResponse("1 & exit").Contains("无效"), "A01 reject unknown");
Assert(Enum.GetValues<Operation>().Length == 11 && Enum.GetValues<Operation>().All(x => Gate.Evaluate(x) == (live ? Decision.RequiresConfirmation : Decision.NotAvailableInPreview)), live ? "B01 confirm all 11" : "B01 deny all 11");
Assert(Gate.Evaluate((Operation)999) == Decision.Unknown, "B01 unknown operation");
using (store.Acquire())
    Assert(Rejects<IOException>(() => store.Acquire()), "B03 exclusive lock");
using (store.Acquire()) Assert(true, "B03 released");
store.Save("self-check.json", "old"u8);
string path = Path.Combine(store.Root,"self-check.json");
using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
    Assert(Rejects<IOException>(() => store.Save("self-check.json", "new"u8)), "B08 sharing violation");
Assert(File.ReadAllText(path) == "old" && Directory.GetFiles(store.Root,"*.tmp").Length == 0, "B08 preserve original");
store.Save("self-check.json", "new"u8);
Assert(File.ReadAllText(path) == "new", "B08 atomic replace");
Assert(Rejects<ArgumentException>(() => store.Save("../outside", "invalid"u8)), "B08 path containment");
var foreign = Directory.CreateDirectory(Path.Combine(root, "foreign", ".local"));
File.WriteAllText(Path.Combine(foreign.FullName, "marker"),"untouched");
Assert(Rejects<InvalidDataException>(() => new LocalStore(foreign.Parent!.FullName)) && foreign.GetFiles().Length == 1, "A02 reject foreign data");
for (int i=0;i<202;i++) store.Log(EventCode.Open);
Assert(File.ReadLines(Path.Combine(store.Root,"events.log")).Count()==200, "bounded log");
var flight = new SingleFlight<int>();
var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
var first = flight.Start(() => release.Task);
Assert(first == flight.Start(() => Task.FromResult(2)), "B10 coalesce");
release.SetResult(1);
Assert(await first == 1, "B10 original result");
try { await flight.Start(() => Task.FromException<int>(new IOException())); } catch (IOException) { }
Assert(await flight.Start(() => Task.FromResult(3)) == 3, "B09 retry after failure");
await RecoveryChecks.Run(root,Assert);
await RecoveryPolicyChecks.Run(root,Assert);
await ConfigurationChecks.Run();
await IntegrationChecks.Run();
await MaintenanceChecks.Run();
await AuditChecks.Run();
await StaticConfigChecks.Run(root, Assert);
await StaticMaintenanceChecks.Run(root, Assert);
await StaticRecoveryChecks.Run(root, Assert);
await StaticAuditChecks.Run(root, Assert);
Console.WriteLine($"{count} checks passed.");
return 0;
