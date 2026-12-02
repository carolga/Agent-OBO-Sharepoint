using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Underwriting.Api;

public sealed record ProtectedCallbackContext(
    string KeyId, byte[] WrappedKey, byte[] Nonce, byte[] Tag, byte[] Ciphertext);

public interface ICallbackContextProtector
{
    Task<ProtectedCallbackContext> ProtectAsync(
        HostedToolContext context, string binding, CancellationToken cancellationToken);
    Task<HostedToolContext> UnprotectAsync(
        ProtectedCallbackContext context, string binding, CancellationToken cancellationToken);
}

public sealed class CallbackContextProtector(
    StateOptions options, TokenCredential credential, ILogger<CallbackContextProtector> logger)
    : ICallbackContextProtector
{
    public async Task<ProtectedCallbackContext> ProtectAsync(
        HostedToolContext context, string binding, CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(context);
        try
        {
            var client = new CryptographyClient(new Uri(options.CallbackKeyId), credential);
            var wrapped = await client.WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, key, cancellationToken);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var ciphertext = new byte[plaintext.Length];
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(binding));
            return new ProtectedCallbackContext(
                wrapped.KeyId, wrapped.EncryptedKey, nonce, tag, ciphertext);
        }
        catch (Exception exception) when (exception is RequestFailedException or CryptographicException)
        {
            throw Unavailable(exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task<HostedToolContext> UnprotectAsync(
        ProtectedCallbackContext context, string binding, CancellationToken cancellationToken)
    {
        var configured = new Uri(options.CallbackKeyId);
        if (!Uri.TryCreate(context.KeyId, UriKind.Absolute, out var stored) ||
            !string.Equals(stored.GetLeftPart(UriPartial.Authority),
                configured.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            stored.AbsolutePath.Trim('/').Split('/') is not ["keys", var name, _] ||
            name != configured.AbsolutePath.Trim('/').Split('/')[1] ||
            stored.Query.Length != 0 || stored.Fragment.Length != 0 ||
            context.Nonce.Length != 12 || context.Tag.Length != 16)
            throw new StateStoreException(503, "The callback credential protection metadata is invalid.");

        byte[]? key = null;
        var plaintext = new byte[context.Ciphertext.Length];
        try
        {
            var client = new CryptographyClient(stored, credential);
            var unwrapped = await client.UnwrapKeyAsync(
                KeyWrapAlgorithm.RsaOaep256, context.WrappedKey, cancellationToken);
            key = unwrapped.Key;
            using var aes = new AesGcm(key, context.Tag.Length);
            aes.Decrypt(context.Nonce, context.Ciphertext, context.Tag, plaintext, Encoding.UTF8.GetBytes(binding));
            return JsonSerializer.Deserialize<HostedToolContext>(plaintext)
                ?? throw new JsonException("The callback context is missing.");
        }
        catch (Exception exception) when (
            exception is RequestFailedException or CryptographicException or JsonException)
        {
            throw Unavailable(exception);
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private StateStoreException Unavailable(Exception exception)
    {
        logger.LogWarning("Callback credential protection failed: {ErrorType}.", exception.GetType().Name);
        return new StateStoreException(503, "Callback credential protection is unavailable.");
    }
}
