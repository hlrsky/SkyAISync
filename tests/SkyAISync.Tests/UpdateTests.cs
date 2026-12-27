using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class UpdateTests
{
    [TestMethod]
    [DataRow("v1.10.0", true)]
    [DataRow("1.9.0", false)]
    [DataRow("v1.8.9", false)]
    public async Task CheckAsync_StableTag_ComparesVersionsNumerically(string tag, bool available)
    {
        var result = await Check(HttpStatusCode.OK, $$"""{"tag_name":"{{tag}}"}""");
        Assert.AreEqual(available, result.HasUpdate);
        Assert.AreEqual(available ? UpdateState.Available : UpdateState.Current, result.State);
    }

    [TestMethod]
    [DataRow("not-json")]
    [DataRow("{}")]
    [DataRow("{\"tag_name\":\"v1.10.0-rc.1\"}")]
    [DataRow("{\"tag_name\":\"v1.10.0\",\"draft\":true}")]
    [DataRow("{\"tag_name\":\"v1.10.0\",\"prerelease\":true}")]
    [DataRow("{\"tag_name\":\"https://example.org\"}")]
    public async Task CheckAsync_InvalidResponse_NeverOffersAnUpdate(string json)
    {
        Assert.AreEqual(UpdateState.Invalid, (await Check(HttpStatusCode.OK, json)).State);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task CheckAsync_NoReleaseOrNoAccess_DoesNotClaimCurrent(int status)
    {
        var result = await Check((HttpStatusCode)status, "");
        Assert.AreEqual(UpdateState.Unavailable, result.State);
    }

    [TestMethod]
    public async Task CheckAsync_PrivateRelease_OnlyAuthenticatesTheReleaseRequest()
    {
        using var client = new HttpClient(new Stub(request =>
        {
            Assert.AreEqual("api.github.com", request.RequestUri?.Host);
            Assert.AreEqual("Bearer test-only", request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v2.0.0"}""") };
        }));

        var result = await UpdateCheck.CheckAsync(client, new Version(1, 9, 0), "test-only");
        Assert.IsTrue(result.HasUpdate);
        Assert.IsNull(client.DefaultRequestHeaders.Authorization);
    }

    [TestMethod]
    public async Task CheckAsync_Offline_CanRetry()
    {
        using var client = new HttpClient(new Stub(_ => throw new HttpRequestException()));
        var result = await UpdateCheck.CheckAsync(client, new Version(1, 9, 0));
        Assert.AreEqual(UpdateState.Offline, result.State);
    }

    // 更新测试固定响应，不依赖仓库可见性、外网或个人授权。
    private static async Task<UpdateResult> Check(HttpStatusCode status, string body)
    {
        using var client = new HttpClient(new Stub(request =>
        {
            Assert.AreEqual("https://api.github.com/repos/hlrsky/SkyAISync/releases/latest", request.RequestUri?.AbsoluteUri);
            Assert.IsNull(request.Headers.Authorization);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }));
        return await UpdateCheck.CheckAsync(client, new Version(1, 9, 0));
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request));
    }
}
