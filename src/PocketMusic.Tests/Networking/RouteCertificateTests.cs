using System.Net.Security;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Networking;

public sealed class RouteCertificateTests
{
    private const string Host = "music.youtube.com";
    private const string Cover = "www.google.com";

    private TestCertificates _certificates = null!;

    [OneTimeSetUp]
    public void SetUp() => _certificates = new TestCertificates();

    [OneTimeTearDown]
    public void TearDown() => _certificates.Dispose();

    [TestCase(Host, SslPolicyErrors.RemoteCertificateNameMismatch, true, TestName = "The real host is taken")]
    [TestCase("*.youtube.com", SslPolicyErrors.RemoteCertificateNameMismatch, true, TestName = "A wildcard of the real host is taken")]
    [TestCase(Cover, SslPolicyErrors.None, true, TestName = "The cover name is taken")]
    [TestCase("*.google.com", SslPolicyErrors.None, true, TestName = "A wildcard of the cover name is taken")]
    [TestCase("*.com", SslPolicyErrors.RemoteCertificateNameMismatch, false, TestName = "A wildcard stands for one label only")]
    [TestCase("youtube.com", SslPolicyErrors.RemoteCertificateNameMismatch, false, TestName = "A parent domain is not the host")]
    [TestCase("example.com", SslPolicyErrors.RemoteCertificateNameMismatch, false, TestName = "A foreign name is refused")]
    [TestCase(Host, SslPolicyErrors.RemoteCertificateChainErrors, false, TestName = "A fault of the chain is refused for the real host")]
    [TestCase(Cover, SslPolicyErrors.RemoteCertificateChainErrors, false, TestName = "A fault of the chain is refused for the cover name")]
    [TestCase(Host, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, false,
        TestName = "A fault of the chain is refused next to another name")]
    public void TheNameIsOfTheHostOrTheCoverAndTheChainHasNoFault(string name, SslPolicyErrors errors, bool trusted) =>
        Assert.That(RouteCertificate.IsTrusted(_certificates.Issue(name), errors, Host, Cover), Is.EqualTo(trusted));

    [Test]
    public void AServerWithoutACertificateIsRefused() =>
        Assert.That(RouteCertificate.IsTrusted(null, SslPolicyErrors.RemoteCertificateNotAvailable, Host, Cover), Is.False);
}
