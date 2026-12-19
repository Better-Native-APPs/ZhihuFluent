using System.Security.Cryptography;
using System.Text.Json;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Core.Storage;

public sealed class DpapiZhihuCookieStore : IZhihuCookieStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DpapiZhihuCookieStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZhihuFluent", "session.dat")) { }

    public DpapiZhihuCookieStore(string path) => _path = path;

    public async Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is required to store Zhihu session cookies.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
                return null;
            var encrypted = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<ZhihuSessionCookies>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is required to store Zhihu session cookies.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temp = _path + ".tmp";
        try
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(cookies);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            await File.WriteAllBytesAsync(temp, encrypted, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            finally { _gate.Release(); }
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { File.Delete(_path); }
        finally { _gate.Release(); }
    }
}
