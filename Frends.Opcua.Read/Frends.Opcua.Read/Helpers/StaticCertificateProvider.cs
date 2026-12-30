using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Security.Certificates;

namespace Frends.Opcua.Read.Helpers;

/// <summary>
/// Certificate provider that returns an already loaded certificate.
/// </summary>
internal sealed class StaticCertificateProvider : ICertificateProvider
{
    private readonly Certificate certificate;

    internal StaticCertificateProvider(Certificate certificate)
    {
        this.certificate = certificate;
    }

    /// <summary>
    /// Returns a new reference to the wrapped certificate.
    /// </summary>
    /// <param name="identifier">Certificate identifier.</param>
    /// <param name="passwordProvider">Password provider.</param>
    /// <param name="applicationUri">Application URI.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The certificate.</returns>
    public ValueTask<Certificate> GetPrivateKeyCertificateAsync(
        CertificateIdentifier identifier,
        ICertificatePasswordProvider passwordProvider,
        string applicationUri,
        CancellationToken ct = default)
    {
        return new ValueTask<Certificate>(certificate.AddRef());
    }

    /// <summary>
    /// Returns a new reference to the wrapped certificate.
    /// </summary>
    /// <param name="thumbprint">Certificate thumbprint.</param>
    /// <returns>The certificate.</returns>
    public Certificate TryGetPrivateKeyCertificate(string thumbprint)
    {
        return certificate.AddRef();
    }
}
