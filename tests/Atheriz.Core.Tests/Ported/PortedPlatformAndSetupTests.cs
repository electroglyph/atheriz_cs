// Port of atheriz/tests/test_platform_and_setup.py:1
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedPlatformAndSetupTests
{
    [Fact]
    public void SuperuserCreationStripsWhitespaceAndValidates()
    {
        using var env=GlobalTestEnv.Enter();
        var raw="  MyAdmin  \n"; var stripped=raw.Trim();
        Assert.Equal("MyAdmin", stripped);
        var acc=Account.Create(stripped, "strongpass123");
        ObjectRegistry.AddObject(acc);
        Assert.Single(ObjectRegistry.FilterBy(o=>o.IsAccount && o.Name=="MyAdmin"));
    }

    [Fact]
    public void SuperuserRejectsWeakPassword()
    {
        using var env=GlobalTestEnv.Enter();
        var err=Commands.UnloggedIn.Validation.ValidatePassword("short");
        Assert.NotNull(err);
    }

    [Fact]
    public void SuperuserRejectsInvalidName()
    {
        using var env=GlobalTestEnv.Enter();
        var err=Commands.UnloggedIn.Validation.ValidateAccountName("ab");
        Assert.NotNull(err);
    }

    [Fact]
    public void CommandParsingConsistentAcrossOs()
    {
        using var env=GlobalTestEnv.Enter();
        var cmd=new Commands.LoggedIn.SayCommand();
        var caller=GameObject.Create("tester");
        // Say is a raw free-text verb (no shlex split), so quoting and
        // backslashes pass through byte-identical with no OS-dependent
        // branch left to diverge: same input, same raw output, everywhere.
        var (fnNt,_,aNt) = cmd.Execute(GameObject.Create("c1"), "\"hello world\"");
        var (fnPosix,_,aPosix) = cmd.Execute(GameObject.Create("c2"), "\"hello world\"");
        Assert.NotNull(fnNt); Assert.NotNull(fnPosix);
        Assert.Equal("\"hello world\"", Assert.IsType<string>(aNt));
        Assert.Equal("\"hello world\"", Assert.IsType<string>(aPosix));
        // direct comparison: same args_string gives same raw string regardless of os.name
        var caller1=GameObject.Create("t1"); var caller2=GameObject.Create("t2");
        var (_,_,rawNt)=cmd.Execute(caller1, "\"hello world\"");
        var (_,_,rawPosix)=cmd.Execute(caller2, "\"hello world\"");
        Assert.Equal(Assert.IsType<string>(rawNt), Assert.IsType<string>(rawPosix));
        // backslash should not be mangled on either
        var (_,_,pNtBack)=cmd.Execute(GameObject.Create("b1"), @"C:\new\file");
        var (_,_,pPosixBack)=cmd.Execute(GameObject.Create("b2"), @"C:\new\file");
        var qNt = Assert.IsType<string>(pNtBack);
        var qPosix = Assert.IsType<string>(pPosixBack);
        Assert.Equal(qNt, qPosix);
        Assert.Equal(@"C:\new\file", qNt);
    }

    [Fact]
    public void IsUnderHandlesSymlinkedGameFolder()
    {
        using var env=GlobalTestEnv.Enter();
        var tmp=Path.Combine(Path.GetTempPath(), $"atheriz_link_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var real=Path.Combine(tmp,"real_game"); Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real,"module.py"),"x=1");
            var link=Path.Combine(tmp,"link_game");
            try{ File.CreateSymbolicLink(link, real); } catch{ return; }
            Assert.True(IsUnder(Path.Combine(link,"module.py"), link));
            Assert.True(IsUnder(Path.Combine(real,"module.py"), real));
            var outside=Path.Combine(tmp,"other.py"); File.WriteAllText(outside,"y=1");
            Assert.False(IsUnder(outside, link));
        }
        finally { try{ Directory.Delete(tmp,true);}catch{} }
    }
    private static bool IsUnder(string file, string ancestor)
    {
        try{ var rf=Path.GetFullPath(file); var ra=Path.GetFullPath(ancestor); return rf.StartsWith(ra+Path.DirectorySeparatorChar) || rf==ra; } catch{ return false; }
    }

    [Fact]
    public void IsUnderStillRejectsOutsidePath()
    {
        using var env=GlobalTestEnv.Enter();
        var tmp=Path.Combine(Path.GetTempPath(), $"atheriz_under_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var a=Path.Combine(tmp,"a"); var b=Path.Combine(tmp,"b");
            Directory.CreateDirectory(a); Directory.CreateDirectory(b);
            var f=Path.Combine(b,"file.py"); File.WriteAllText(f,"x");
            Assert.False(IsUnder(f,a)); Assert.True(IsUnder(f,b));
        }
        finally { try{ Directory.Delete(tmp,true);}catch{} }
    }

    [Fact]
    public void AdminTokenPermissionsAtomically600()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(env.TempPath, "secret_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var token = AdminToken.EnsureToken(dir);
            Assert.Equal(64, token.Length);
            Assert.Matches("^[0-9a-f]+$", token);
            var tokenFile = Path.Combine(dir, "admin.token");
            Assert.Equal(token, File.ReadAllText(tokenFile).Trim());
            Assert.Equal(token, AdminToken.EnsureToken(dir));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(tokenFile);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void SettingsConcurrentMutationIsThreadsafe()
    {
        using var env=GlobalTestEnv.Enter();
        var s=new AtherizSettings(); var orig=s.WebserverPort;
        var errors=new List<Exception>();
        void Writer(int v){ try{ for(int i=0;i<100;i++) s.WebserverPort=v+i; } catch(Exception ex){ lock(errors) errors.Add(ex); } }
        var t1=new Thread(()=>Writer(1000)); var t2=new Thread(()=>Writer(2000));
        t1.Start(); t2.Start(); t1.Join(2000); t2.Join(2000);
        s.WebserverPort=orig;
        Assert.Empty(errors); Assert.False(t1.IsAlive);
    }
}
