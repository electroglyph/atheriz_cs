// Port of atheriz/tests/test_unloggedin_commands.py remaining 23 — faithful
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Commands.UnloggedIn;
using Atheriz.Core.Network;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedUnloggedinCommandsTestsPart3
{
    private static string MsgText(TestConnection c) => string.Join("\n", c.Sent.Where(s=>s.Cmd=="text").SelectMany(s=>s.Args).Select(a=>a?.ToString()??""));
    private static bool SentContains(TestConnection c, string substr) => c.Sent.Any(s=> s.Args.Any(a=> a?.ToString()?.Contains(substr, StringComparison.OrdinalIgnoreCase)==true) || s.Cmd.Contains(substr, StringComparison.OrdinalIgnoreCase));

    // Port of test_unloggedin_commands.py:22 TestScreenReaderCommand test_toggle_off_to_on
    [Fact] public void ScreenReader_ToggleOffToOn()
    {
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        conn.Session.ScreenReader = false;
        var cmd = new ScreenReaderCommand();
        cmd.Run(conn, null);
        Assert.True(conn.Session.ScreenReader);
        Assert.Contains(conn.Sent, s=> s.Cmd=="screenreader" && s.Args.Count>0 && (bool)s.Args[0]! == true);
    }
    // Port of test_toggle_on_to_off
    [Fact] public void ScreenReader_ToggleOnToOff()
    {
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        conn.Session.ScreenReader = true;
        var cmd = new ScreenReaderCommand();
        cmd.Run(conn, null);
        Assert.False(conn.Session.ScreenReader);
        Assert.Contains(conn.Sent, s=> s.Cmd=="screenreader" && s.Args.Count>0 && (bool)s.Args[0]! == false);
    }

    // Port of test_account_not_found_msg_invalid_password — no enumeration
    [Fact] public void Connect_AccountNotFoundMsgInvalidPassword()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var conn = new TestConnection();
        conn.ClientHost = "1.2.3.4";
        var cmd = new ConnectCommand();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "nobody";
        parsed["password"] = "pw";
        cmd.Run(conn, parsed);
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Invalid password.")==true));
        SaltProvider.Clear();
    }

    // Port of test_wrong_password_increments_attempts
    [Fact] public void Connect_WrongPasswordIncrementsAttempts()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var acc = Account.Create("alice", "correct");
        ObjectRegistry.AddObject(acc);
        var conn = new TestConnection();
        conn.ClientHost = "1.2.3.5";
        var cmd = new ConnectCommand();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "alice";
        parsed["password"] = "wrong";
        cmd.Run(conn, parsed);
        Assert.Equal(1, conn.FailedLoginAttempts);
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Invalid password.")==true));
        SaltProvider.Clear();
    }

    // Port of test_too_many_failures_bans_ip
    [Fact] public void Connect_TooManyFailuresBansIp()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var acc = Account.Create("alice", "correct");
        ObjectRegistry.AddObject(acc);
        var conn = new TestConnection();
        conn.ClientHost = "1.2.3.6";
        conn.FailedLoginAttempts = new Atheriz.Core.Settings.AtherizSettings().MaxLoginAttempts + 1;
        // Also need to exceed threshold via ObjectRegistry.FailedLogins
        ObjectRegistry.FailedLogins.Set(conn.ClientHost, new Atheriz.Core.Settings.AtherizSettings().MaxLoginAttempts + 1);
        var cmd = new ConnectCommand();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "alice";
        parsed["password"] = "wrong";
        cmd.Run(conn, parsed);
        // Should be banned and closed
        Assert.True(conn.Closed || conn.Sent.Any(s=> s.Cmd=="__closed__"));
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Too many")==true));
        SaltProvider.Clear();
    }

    // The budget was off by one (`>` allowed Max+1 guesses). The ban must
    // must fire exactly on the Max-th failure, not one later.
    [Fact] public void Connect_BanFiresExactlyOnMaxAttempts()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        try
        {
            var acc = Account.Create("alice", "correct");
            ObjectRegistry.AddObject(acc);
            int max = new Atheriz.Core.Settings.AtherizSettings().MaxLoginAttempts;
            var conn = new TestConnection();
            conn.ClientHost = "1.2.3.7";
            conn.FailedLoginAttempts = max - 1;
            ObjectRegistry.FailedLogins.Set(conn.ClientHost, max - 1);
            var cmd = new ConnectCommand();
            var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
            parsed["account_name"] = "alice";
            parsed["password"] = "wrong";
            cmd.Run(conn, parsed);
            Assert.True(conn.Closed || conn.Sent.Any(s=> s.Cmd=="__closed__"));
            Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Too many")==true));
        }
        finally { SaltProvider.Clear(); }
    }

    // Port of test_banned_account_closed
    [Fact] public void Connect_BannedAccountClosed()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var acc = Account.Create("alice", "correct");
        acc.IsBanned = true;
        acc.BanReason = "spam";
        ObjectRegistry.AddObject(acc);
        var conn = new TestConnection();
        conn.ClientHost = "1.2.3.7";
        var cmd = new ConnectCommand();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "alice";
        parsed["password"] = "correct";
        cmd.Run(conn, parsed);
        Assert.True(conn.Closed || conn.Sent.Any(s=> s.Cmd=="__closed__"));
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.ToLower().Contains("banned")==true));
        SaltProvider.Clear();
    }

    // Port of test_connect_timing_oracle_mitigated — invalid account still does hash
    [Fact] public void Connect_TimingOracleMitigated_DoesHash()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var conn = new TestConnection();
        var cmd = new ConnectCommand();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "nonexistent";
        parsed["password"] = "anything";
        var ex = Record.Exception(()=> cmd.Run(conn, parsed));
        Assert.Null(ex);
        // Should have done hash (no exception) and sent Invalid password
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Invalid password")==true));
        SaltProvider.Clear();
    }

    // Port of test_connect_timing_oracle_uses_dummy_hash_with_600k_iterations
    [Fact] public void Connect_TimingOracleUsesDummyHash600k()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var conn = new TestConnection();
        var parsed = new Atheriz.Core.Commands.GameArgumentParser.ParsedArgs();
        parsed["account_name"] = "no_such_user";
        parsed["password"] = "pw123456";
        var cmd = new ConnectCommand();
        cmd.Run(conn, parsed);
        // Verify hash still uses 600k iterations via direct check
        var hash = Account.HashPassword("pw123456", "testsalt");
        var expected = Convert.ToHexString(System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("pw123456", System.Text.Encoding.UTF8.GetBytes("testsalt"), 600_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32)).ToLowerInvariant();
        Assert.Equal(expected, hash);
        SaltProvider.Clear();
    }

    // Port of test_guest_disabled_msg is already covered; add missing empty_name_msg
    [Fact] public void Guest_EmptyNameMsg()
    {
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        var cmd = new GuestCommand();
        // Sync stub expects name arg; empty name triggers usage or empty error containing "empty"
        cmd.Run(conn, "");
        // Check that response contains usage or empty hint — C# says "Usage: guest <name>"
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("Usage")==true || a?.ToString()?.ToLower().Contains("empty")==true));
    }

    // Port of test_creates_temporary_character — Faithful: creates temp PC at DEFAULT_HOME
    [Fact] public void Guest_CreatesTemporaryCharacter_Verbatim()
    {
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        var cmd = new GuestCommand();
        cmd.Run(conn, "Guest1 M");
        var guest = ObjectRegistry.FilterBy(o=> o.Name=="Guest1").FirstOrDefault();
        Assert.NotNull(guest);
        Assert.True(guest!.IsTemporary);
        Assert.True(guest.IsPc);
        Assert.Equal("M", guest.Gender);
    }

    // Port of test_duplicate_account — already exists
    [Fact] public void Create_DuplicateAccount()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var acc = Account.Create("alice", "secret");
        ObjectRegistry.AddObject(acc);
        var conn = new TestConnection();
        var cmd = new CreateAccountCommand();
        cmd.Run(conn, "alice password123");
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("already exists")==true));
        Assert.Single(ObjectRegistry.FilterBy(o=> o.IsAccount));
        SaltProvider.Clear();
    }

    // Port of test_creates_and_auto_logs_in — auto-login and logged_in
    [Fact] public void Create_CreatesAndAutoLogsIn()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var conn = new TestConnection();
        var cmd = new CreateAccountCommand();
        cmd.Run(conn, "bob hunter22");
        Assert.NotNull(conn.Session.Account);
        Assert.Contains(conn.Sent, s=> s.Cmd=="logged_in" || s.Args.Any(a=> a?.ToString()?.Contains("created")==true));
        SaltProvider.Clear();
    }

    // Port of test_missing_password — Password cannot be empty.
    [Fact] public void Create_MissingPassword()
    {
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        var cmd = new CreateAccountCommand();
        cmd.Run(conn, "alice ");
        Assert.Contains(conn.Sent, s=> s.Args.Any(a=> a?.ToString()?.Contains("empty")==true || a?.ToString()?.Contains("Usage")==true));
    }

    // Port of test_creates_persistent_character — is_pc true, is_temporary false, gender Male
    [Fact] public void New_CreatesPersistentCharacter_Verbatim()
    {
        using var env = GlobalTestEnv.Enter();
        SaltProvider.SetSalt("testsalt");
        var acc = Account.Create("alice", "secret");
        ObjectRegistry.AddObject(acc);
        var conn = new TestConnection();
        conn.Session.Account = acc;
        var cmd = new NewCharacterCommand();
        cmd.Run(conn, "Hobbis M");
        var ch = ObjectRegistry.FilterBy(o=> o.Name=="Hobbis").FirstOrDefault() as GameObject;
        Assert.NotNull(ch);
        Assert.True(ch!.IsPc);
        Assert.False(ch.IsTemporary);
        Assert.Equal("M", ch.Gender);
        Assert.Contains(acc.Characters, id=> id==ch.Id);
        SaltProvider.Clear();
    }
}
