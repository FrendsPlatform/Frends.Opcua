using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frends.Opcua.Read.Definitions;
using Frends.Opcua.Read.Enums;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Security.Certificates;

namespace Frends.Opcua.Read.Helpers;

internal static class SessionFactory
{
    internal static async Task<OpcUaSession> CreateAsync(
    Options options,
    Connection connection,
    CancellationToken cancellationToken)
    {
        var telemetry = DefaultTelemetry.Create(static _ => { });
        var config = await BuildApplicationConfiguration(options, connection, telemetry, cancellationToken);
        var path = !string.IsNullOrWhiteSpace(connection.Path)
            ? $"/{connection.Path.TrimStart('/').TrimEnd('/')}"
            : string.Empty;
        var serverUrl = $"opc.tcp://{connection.ServerName}:{connection.Port}{path}";

        var endpointConfig = EndpointConfigurationExtensions.Create(config);
        endpointConfig.MaxMessageSize = 4194304;
        endpointConfig.MaxByteStringLength = 1048576;
        endpointConfig.MaxArrayLength = 65536;

        using var discoveryClient = await DiscoveryClient.CreateAsync(new Uri(serverUrl), endpointConfig, telemetry, ct: cancellationToken);
        var endpoints = await discoveryClient.GetEndpointsAsync(default, cancellationToken);

        var selectedEndpoint = endpoints.ToArray().FirstOrDefault(ep =>
            ep.SecurityMode == GetMessageSecurityMode(connection.SecurityMode) &&
            ep.SecurityPolicyUri == GetSecurityPolicy(connection.SecurityPolicy))
            ?? throw new InvalidOperationException(
                $"No endpoint found matching SecurityMode={connection.SecurityMode} " +
                $"and SecurityPolicy={connection.SecurityPolicy}.");

        var configuredEndpoint = new ConfiguredEndpoint(null, selectedEndpoint, endpointConfig);

        await configuredEndpoint.UpdateFromServerAsync(
            new Uri(serverUrl),
            GetMessageSecurityMode(connection.SecurityMode),
            GetSecurityPolicy(connection.SecurityPolicy),
            telemetry,
            cancellationToken).ConfigureAwait(false);

        var resources = new List<IDisposable> { (IDisposable)telemetry };
        var userIdentity = await CreateUserIdentity(connection, resources, cancellationToken);

        var session = await new DefaultSessionFactory(telemetry).CreateAsync(
            config,
            configuredEndpoint,
            updateBeforeConnect: false,
            sessionName: options.ApplicationName,
            sessionTimeout: (uint)(connection.SessionTimeout * 1000),
            identity: userIdentity,
            preferredLocales: default,
            ct: cancellationToken).ConfigureAwait(false);

        return new OpcUaSession(session, resources);
    }

    private static async Task<ApplicationConfiguration> BuildApplicationConfiguration(
    Options options,
    Connection connection,
    ITelemetryContext telemetry,
    CancellationToken cancellationToken)
    {
        var pkiPath = string.IsNullOrWhiteSpace(options.PkiRootPath) ? Path.Combine(Path.GetTempPath(), "opcua-client") : options.PkiRootPath;

        var config = new ApplicationConfiguration(telemetry)
        {
            ApplicationName = options.ApplicationName,
            ApplicationUri = $"urn:{System.Net.Dns.GetHostName()}:{options.ApplicationName}",
            ApplicationType = ApplicationType.Client,

            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiPath, "own"),
                    SubjectName = $"CN={options.ApplicationName.Replace(" ", "-")}",
                },
                TrustedPeerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiPath, "trusted"),
                },
                TrustedIssuerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiPath, "issuer"),
                },
                RejectedCertificateStore = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiPath, "rejected"),
                },
                AutoAcceptUntrustedCertificates = connection.AutoAcceptUntrustedCertificates,
                AddAppCertToTrustedStore = false,
            },

            TransportQuotas = new TransportQuotas
            {
                OperationTimeout = connection.ConnectionTimeout * 1000,
                MaxStringLength = 1048576,
                MaxByteStringLength = 1048576,
                MaxArrayLength = 65536,
                MaxMessageSize = 4194304,
                MaxBufferSize = 65536,
            },

            ClientConfiguration = new ClientConfiguration
            {
                DefaultSessionTimeout = connection.SessionTimeout * 1000,
            },

            TraceConfiguration = new TraceConfiguration(),
        };

        await config.ValidateAsync(ApplicationType.Client, cancellationToken);

        if (connection.SecurityMode != OpcMessageSecurityMode.None)
            await SetupApplicationCertificateAsync(config, connection, telemetry, cancellationToken);
        return config;
    }

    private static async Task<UserIdentity> CreateUserIdentity(Connection connection, List<IDisposable> resources, CancellationToken cancellationToken)
    {
        switch (connection.Authentication)
        {
            case AuthenticationMode.Anonymous:
                return new UserIdentity();
            case AuthenticationMode.UsernamePassword:
                return new UserIdentity(connection.Username, Encoding.UTF8.GetBytes(connection.Password));
            case AuthenticationMode.Certificate:
                // The certificate must stay alive for the lifetime of the session
                var certificate = Certificate.From(LoadCertificate(connection));
                resources.Add(certificate);
                return await UserIdentity.CreateAsync(
                    new CertificateIdentifier { Thumbprint = certificate.Thumbprint },
                    new CertificatePasswordProvider(string.Empty),
                    new StaticCertificateProvider(certificate),
                    cancellationToken);

            default:
                throw new ArgumentOutOfRangeException(nameof(connection), connection.Authentication, null);
        }
    }

    private static X509Certificate2 LoadCertificate(Connection connection)
    {
        var ext = Path.GetExtension(connection.CertificatePath).ToLowerInvariant();

        if (connection.SecurityMode != OpcMessageSecurityMode.SignAndEncrypt)
            throw new ArgumentException("Certificate authentication requires SecurityMode SignAndEncrypt.", nameof(connection));

        return ext switch
        {
            ".pfx" or ".p12" => LoadPkcs12(connection.CertificatePath, connection.CertificatePassword),

            ".der" or ".crt" => LoadDerWithPrivateKey(connection),

            _ => throw new NotSupportedException($"Certificate format '{ext}' is not supported. Use .pfx, .p12, .der, or .crt."),
        };
    }

    private static X509Certificate2 LoadPkcs12(string path, string password)
    {
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.Exportable);
#else
        return new X509Certificate2(path, password, X509KeyStorageFlags.Exportable);
#endif
    }

    private static X509Certificate2 LoadCertificateFile(string path)
    {
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadCertificateFromFile(path);
#else
        return new X509Certificate2(path);
#endif
    }

    private static X509Certificate2 LoadDerWithPrivateKey(Connection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.PrivateKeyPath))
            throw new ArgumentException("PrivateKeyPath is required when using a DER/CRT certificate.");

        var cert = LoadCertificateFile(connection.CertificatePath);
        var privateKey = RSA.Create();
        privateKey.ImportFromPem(File.ReadAllText(connection.PrivateKeyPath));
        return cert.CopyWithPrivateKey(privateKey);
    }

    private static async Task SetupApplicationCertificateAsync(
    ApplicationConfiguration config,
    Connection connection,
    ITelemetryContext telemetry,
    CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(connection.ApplicationCertificatePath))
        {
            if (!File.Exists(connection.ApplicationCertificatePath))
                throw new FileNotFoundException("Application certificate file not found.", connection.ApplicationCertificatePath);

            using var certificate = Certificate.From(LoadPkcs12(connection.ApplicationCertificatePath, connection.ApplicationCertificatePassword));
            using var store = new CertificateStoreIdentifier(config.SecurityConfiguration.ApplicationCertificate.StorePath, CertificateStoreType.Directory, false).OpenStore(telemetry);
            await store.AddAsync(certificate, connection.ApplicationCertificatePassword?.ToCharArray());
            config.SecurityConfiguration.ApplicationCertificate.SubjectName = certificate.Subject;
        }

        // Creates a self-signed application certificate when none is available
        var application = new ApplicationInstance(config, telemetry);
        await application.CheckApplicationInstanceCertificatesAsync(true, null, cancellationToken);
    }

    private static string GetSecurityPolicy(OpcSecurityPolicy policy)
    {
        return policy switch
        {
            OpcSecurityPolicy.None => SecurityPolicies.None,
            OpcSecurityPolicy.Basic256Sha256 => SecurityPolicies.Basic256Sha256,
            OpcSecurityPolicy.Aes128Sha256RsaOaep => SecurityPolicies.Aes128_Sha256_RsaOaep,
            OpcSecurityPolicy.Aes256Sha256RsaPss => SecurityPolicies.Aes256_Sha256_RsaPss,
            _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, null),
        };
    }

    private static MessageSecurityMode GetMessageSecurityMode(OpcMessageSecurityMode mode)
    {
        return mode switch
        {
            OpcMessageSecurityMode.None => MessageSecurityMode.None,
            OpcMessageSecurityMode.Sign => MessageSecurityMode.Sign,
            OpcMessageSecurityMode.SignAndEncrypt => MessageSecurityMode.SignAndEncrypt,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
    }
}
