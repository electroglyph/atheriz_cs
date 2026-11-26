using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Server.Hosting;

namespace Atheriz.Core.Tests.Features.Regression;

// A bearer token minted before a ban must not keep authorizing the account:
// reuse of the pre-ban token has to fail closed once the ban lands.
[Collection("Ported")]
public class TokenBanRegressionTests
{
    [Fact]
    public void Resolve_BannedAccount_ReturnsNull()
    {
        ObjectRegistry.ClearAll();
        try
        {
            var svc = new GameTokenService();
            var acc = Account.Create("banprobe", "pass12345", "testsalt");
            string token = svc.Mint(acc.Id);
            Assert.Equal(acc.Id, svc.Resolve(token)?.Id);

            acc.IsBanned = true;
            acc.BanReason = "cheating";

            Assert.Null(svc.Resolve(token));
        }
        finally { ObjectRegistry.ClearAll(); }
    }

    [Fact]
    public void Resolve_DeletedAccount_ReturnsNull()
    {
        ObjectRegistry.ClearAll();
        try
        {
            var svc = new GameTokenService();
            var acc = Account.Create("delprobe", "pass12345", "testsalt");
            string token = svc.Mint(acc.Id);
            Assert.Equal(acc.Id, svc.Resolve(token)?.Id);

            acc.IsDeleted = true;

            Assert.Null(svc.Resolve(token));
        }
        finally { ObjectRegistry.ClearAll(); }
    }
}
