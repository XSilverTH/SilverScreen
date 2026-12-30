using System.Security.Cryptography;
using DBus.Services.Secrets;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;

namespace SilverScreen.Infrastructure.Account.Session;

/// <summary>Implements <see cref="ICookieSecretStore" /> via the Freedesktop Secret Service D-Bus API.</summary>
internal sealed class DBusCookieSecretStore(Func<Task<SecretService>> secretServiceFactory) : ICookieSecretStore
{
    private const string Label = ApplicationPaths.Name + " YouTube session";
    private const string ContentType = "application/octet-stream";
    private const string DefaultCollectionAlias = "default";
    private static readonly ILogger Logger = Log.ForContext<DBusCookieSecretStore>();

    private readonly Func<Task<SecretService>> _secretServiceFactory =
        secretServiceFactory ?? throw new ArgumentNullException(nameof(secretServiceFactory));

    public DBusCookieSecretStore()
        : this(() => SecretService.ConnectAsync(EncryptionType.Dh))
    {
    }

    public async Task<byte[]?> LoadAsync()
    {
        byte[]? secret = null;
        try
        {
            var service = await ConnectAsync().ConfigureAwait(false);
            var (unlocked, locked) = await service.SearchItemsAsync(CreateLookupAttributes()).ConfigureAwait(false);

            Item? target = null;
            if (unlocked.Length > 0)
            {
                target = unlocked[0];
            }
            else if (locked.Length > 0)
            {
                target = locked[0];
                if (await target.IsLockedAsync().ConfigureAwait(false))
                {
                    await target.UnlockAsync().ConfigureAwait(false);
                    if (await target.IsLockedAsync().ConfigureAwait(false))
                        throw new SessionPersistenceException(
                            "The Secret Service item is locked and could not be unlocked.");
                }
            }

            if (target is null)
                return null;

            secret = await target.GetSecretAsync().ConfigureAwait(false);
            return secret;
        }
        catch (Exception ex)
        {
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
            throw ex is SessionPersistenceException ? ex : new SessionPersistenceException(ex);
        }
    }

    public async Task SaveAsync(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        try
        {
            var service = await ConnectAsync().ConfigureAwait(false);
            var collection = await GetOrCreateCollectionAsync(service).ConfigureAwait(false);
            var item = await collection.CreateItemAsync(Label, CreateLookupAttributes(), secret, ContentType, true)
                .ConfigureAwait(false);
            if (item is null)
                throw new SessionPersistenceException(
                    "Failed to store secret item in Secret Service (prompt dismissed or rejected).");
        }
        catch (Exception ex) when (ex is not SessionPersistenceException)
        {
            throw new SessionPersistenceException(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async Task DeleteAsync()
    {
        try
        {
            var service = await ConnectAsync().ConfigureAwait(false);
            var (unlocked, locked) = await service.SearchItemsAsync(CreateLookupAttributes()).ConfigureAwait(false);
            foreach (var item in unlocked.Concat(locked))
                await item.DeleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SessionPersistenceException)
        {
            throw new SessionPersistenceException(ex);
        }
    }

    private async Task<SecretService> ConnectAsync()
    {
        try
        {
            return await _secretServiceFactory().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SessionPersistenceException)
        {
            throw new SessionPersistenceException("Failed to connect to the Secret Service over D-Bus.", ex);
        }
    }

    private static async Task<Collection> GetOrCreateCollectionAsync(SecretService service)
    {
        Collection? collection = null;
        try
        {
            collection = await service.GetDefaultCollectionAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to retrieve default Secret Service collection by alias");
        }

        if (collection is null)
            try
            {
                var collections = await service.GetAllCollectionsAsync().ConfigureAwait(false);
                if (collections.Length > 0) collection = collections[0];
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Failed to retrieve all Secret Service collections");
            }

        collection ??= await service.CreateCollectionAsync("Default", DefaultCollectionAlias).ConfigureAwait(false);
        if (collection is null)
            throw new SessionPersistenceException(
                "No Secret Service collection is available and default collection could not be created.");

        if (!await collection.IsLockedAsync().ConfigureAwait(false))
            return collection;

        await collection.UnlockAsync().ConfigureAwait(false);
        if (await collection.IsLockedAsync().ConfigureAwait(false))
            throw new SessionPersistenceException("The Secret Service collection is locked and could not be unlocked.");

        return collection;
    }

    private static Dictionary<string, string> CreateLookupAttributes()
    {
        return new Dictionary<string, string>
        {
            ["application"] = ApplicationPaths.Name,
            ["credential"] = "youtube-manual-session"
        };
    }
}