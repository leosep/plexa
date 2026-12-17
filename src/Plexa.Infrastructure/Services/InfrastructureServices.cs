using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Plexa.Application.Abstractions;

namespace Plexa.Infrastructure.Services;

public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _root;

    public LocalFileStorage(IConfiguration configuration)
    {
        var configured = configuration["Storage:Root"];
        _root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, "storage")
            : Path.GetFullPath(configured);
        Directory.CreateDirectory(_root);
    }

    public async Task<string> SaveAsync(Stream content, string fileName, CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(fileName);
        var key = $"{DateTime.UtcNow:yyyy/MM}/{Guid.NewGuid():N}{extension}";
        var path = Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var stream = File.Create(path);
        await content.CopyToAsync(stream, cancellationToken);
        return key.Replace('\\', '/');
    }

    /// <summary>Resuelve la clave dentro de la raíz; cualquier intento de salir de ella se rechaza.</summary>
    private string ResolvePath(string storageKey)
    {
        var root = Path.GetFullPath(_root);
        var path = Path.GetFullPath(Path.Combine(root, storageKey.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid storage key.");
        }

        return path;
    }

    public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(storageKey);
        if (!File.Exists(path))
        {
            return Task.FromResult<Stream?>(null);
        }

        return Task.FromResult<Stream?>(File.OpenRead(path));
    }

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(storageKey);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public string? GetPublicUrl(string storageKey) => $"/media/file/{Uri.EscapeDataString(storageKey)}";

    public string Root => _root;
}

public sealed class DataProtectionSecretProtector : ISecretProtector
{
    private readonly Microsoft.AspNetCore.DataProtection.IDataProtector _protector;

    public DataProtectionSecretProtector(Microsoft.AspNetCore.DataProtection.IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("Plexa.Mailbox.v1");
    }

    public string Protect(string value) => _protector.Protect(value);

    public string? Unprotect(string value)
    {
        try
        {
            return _protector.Unprotect(value);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>Envía correo por SMTP; en Development escribe el mensaje en el log.</summary>
public sealed class SmtpMailer : IMailer
{
    private readonly IConfiguration _configuration;
    private readonly PlexaDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<SmtpMailer> _logger;

    public SmtpMailer(IConfiguration configuration, PlexaDbContext db, ISecretProtector protector, IHostEnvironment environment, ILogger<SmtpMailer> logger)
    {
        _environment = environment;
        _configuration = configuration;
        _db = db;
        _protector = protector;
        _logger = logger;
    }

    public Task<bool> SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken = default) =>
        SendCoreAsync(to, subject, htmlBody, null, cancellationToken);

    public async Task<bool> SendFromUserMailboxAsync(Guid userId, string to, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        var mailbox = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.UserMailboxes, m => m.UserId == userId, cancellationToken);
        return await SendCoreAsync(to, subject, htmlBody, mailbox, cancellationToken);
    }

    private async Task<bool> SendCoreAsync(string to, string subject, string htmlBody, Domain.Entities.UserMailbox? mailbox, CancellationToken ct)
    {
        var host = mailbox?.SmtpHost ?? _configuration["Smtp:Host"];
        var port = mailbox?.SmtpPort ?? _configuration.GetValue("Smtp:Port", 587);
        var from = mailbox?.Email ?? _configuration["Smtp:From"] ?? "no-reply@plexa.app";
        var password = mailbox?.ProtectedPassword is not null ? _protector.Unprotect(mailbox.ProtectedPassword) : _configuration["Smtp:Password"];

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(password))
        {
            if (_environment.IsDevelopment())
            {
                _logger.LogInformation("[MAIL:console] To={To} From={From} Subject={Subject}\n{Body}", to, from, subject, htmlBody);
            }
            else
            {
                // El cuerpo lleva enlaces de un solo uso (invitación, contraseña): nunca se escribe en los logs.
                _logger.LogWarning("Mail not sent: SMTP is not configured (Smtp__Host / Smtp__Password). Subject={Subject}", subject);
            }

            return false;
        }

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();

        var user = mailbox is null ? _configuration["Smtp:User"] : null;
        var security = port == 465
            ? SecureSocketOptions.SslOnConnect
            : mailbox?.UseStartTls == false ? SecureSocketOptions.None : SecureSocketOptions.StartTls;

        try
        {
            using var client = new SmtpClient { Timeout = 15_000 };
            await client.ConnectAsync(host, port, security, ct);
            await client.AuthenticateAsync(string.IsNullOrWhiteSpace(user) ? from : user, password, ct);
            await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Mail could not be sent through {Host}:{Port}. Subject={Subject}", host, port, subject);
            return false;
        }
    }
}
