using System.Threading.Channels;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordAuth.Services;

internal sealed class AvatarWorker(DiscordAccounts accounts) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        accounts.ProcessAvatarsAsync(stoppingToken);
}

public sealed partial class DiscordAccounts
{
    private sealed record Picture(string DiscordId, string? Hash, string? Discriminator);
    private sealed record LocalPicture(string Path, DateTime Modified, DateTime FileModified);
    private sealed record AvatarWork(PluginConfiguration Config, AccountLink Link, DiscordProfile Profile,
        Picture Picture, LocalPicture? Previous)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Only image metadata is reused. The OAuth profile and membership are
    // live on every login. Pending work and image stamps are protected by _gate.
    private readonly Channel<AvatarWork> _avatarQueue = Channel.CreateBounded<AvatarWork>(128);
    private readonly Dictionary<Guid, AvatarWork> _pending = [];
    private readonly Dictionary<Guid, (Picture Picture, LocalPicture Local)> _saved = [];

    private LocalPicture? LocalAvatar(Guid id)
    {
        var image = users.GetUserById(id)?.ProfileImage;
        return image is not null && File.Exists(image.Path)
            ? new(image.Path, image.LastModified, File.GetLastWriteTimeUtc(image.Path))
            : null;
    }

    private void ForgetAvatar(Guid id)
    {
        _pending.Remove(id);
        _saved.Remove(id);
    }

    // Give fast images a chance to appear on the first page. A slow CDN
    // can finish in the hosted worker after the browser redirects.
    private static async Task WaitForAvatarAsync(Task avatar, CancellationToken token)
    {
        if (!avatar.IsCompleted)
        {
            await Task.WhenAny(avatar, Task.Delay(TimeSpan.FromMilliseconds(100), token));
        }
    }

    private Task QueueAvatar(PluginConfiguration config, AccountLink link, DiscordProfile profile)
    {
        var id = link.UserId;
        try
        {
            var picture = new Picture(profile.Id, profile.Avatar, profile.Discriminator);
            var local = LocalAvatar(id);
            if (_pending.TryGetValue(id, out var pending) && pending.Picture == picture &&
                pending.Previous == local && pending.Link.SameBinding(link) && ReferenceEquals(pending.Config, config))
            {
                return pending.Done.Task;
            }

            // Invalidate a slow older download even when the user switched
            // back to the picture that is already on disk.
            _pending.Remove(id);
            if (_saved.TryGetValue(id, out var saved) && saved.Picture == picture && saved.Local == local)
            {
                return Task.CompletedTask;
            }

            var work = new AvatarWork(config, link, profile, picture, local);
            if (_avatarQueue.Writer.TryWrite(work))
            {
                _pending[id] = work;
                return work.Done.Task;
            }

            logger.LogWarning("Discord avatar queue full. The next sign-in will retry.");
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not check the existing Discord avatar ({ErrorType}).", error.GetType().Name);
        }

        return Task.CompletedTask;
    }

    internal async Task ProcessAvatarsAsync(CancellationToken token)
    {
        try
        {
            await Parallel.ForEachAsync(_avatarQueue.Reader.ReadAllAsync(token),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, DownloadAvatarAsync);
        }
        finally
        {
            _avatarQueue.Writer.TryComplete();
            while (_avatarQueue.Reader.TryRead(out var work))
            {
                work.Done.TrySetResult();
            }
        }
    }

    private async ValueTask DownloadAvatarAsync(AvatarWork work, CancellationToken token)
    {
        var id = work.Link.UserId;
        byte[] bytes = [];
        try
        {
            bytes = await discord.AvatarAsync(work.Profile, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Still complete the pending request during shutdown.
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not download Discord avatar ({ErrorType}).", error.GetType().Name);
        }

        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (!ReferenceEquals(_pending.GetValueOrDefault(id), work))
            {
                return;
            }

            _pending.Remove(id);
            if (bytes.Length == 0 || token.IsCancellationRequested || !ReferenceEquals(work.Config, settings()) ||
                !store.Read().Any(work.Link.SameBinding) || LocalAvatar(id) != work.Previous)
            {
                return;
            }

            if (await SaveAvatarAsync(work.Link, bytes, token) && LocalAvatar(id) is { } local)
            {
                _saved[id] = (work.Picture, local);
            }
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not save Discord avatar for Jellyfin user {UserId} ({ErrorType}).",
                id, error.GetType().Name);
        }
        finally
        {
            _gate.Release();
            work.Done.TrySetResult();
        }
    }

    private async Task<bool> SaveAvatarAsync(AccountLink link, byte[] bytes, CancellationToken token)
    {
        // Older versions alternated between these two paths. Keep whichever
        // is in use so an in-flight Jellyfin image request can still open it.
        // Never replace a local upload or another user's picture.
        var directory = Path.Combine(paths.DataPath, "discord-auth", "avatars");
        var first = Path.Combine(directory, $"{link.UserId:N}.png");
        var second = Path.Combine(directory, $"{link.UserId:N}-2.png");
        var current = users.GetUserById(link.UserId)?.ProfileImage?.Path;
        var owned = current == first || current == second;
        if (owned && File.Exists(current) && new FileInfo(current).Length == bytes.Length &&
            (await File.ReadAllBytesAsync(current, token)).AsSpan().SequenceEqual(bytes))
        {
            return true;
        }

        Directory.CreateDirectory(directory);
        var path = owned ? current! : first;
        var staged = Path.Combine(directory, $"{link.UserId:N}-{Guid.NewGuid():N}.png");
        var backup = staged + ".bak";
        try
        {
            await File.WriteAllBytesAsync(staged, bytes, token);
            if (images.GetImageDimensions(staged) is not { Width: > 0, Height: > 0 })
            {
                return false;
            }

            // UpdateUserAsync also persists policy. Read the approved user
            // again after I/O so an older copy cannot revert other edits.
            var user = link.Manual is null ? OwnedUser(link) : ManualUser(link);
            if (user is null || user.HasPermission(PermissionKind.IsDisabled) || user.ProfileImage?.Path != current)
            {
                return false;
            }

            var previous = user.ProfileImage;
            var replacement = new ImageInfo(path);
            var replacing = File.Exists(path);
            if (replacing)
            {
                File.Replace(staged, path, backup);
            }
            else
            {
                File.Move(staged, path);
            }

            // A fresh ImageInfo advances Jellyfin's image tag even when
            // the path stays the same. Keep a rollback copy until it saves.
            user.ProfileImage = replacement;
            try
            {
                await users.UpdateUserAsync(user);
            }
            catch
            {
                user.ProfileImage = previous;
                if (replacing)
                {
                    File.Move(backup, path, overwrite: true);
                }
                else
                {
                    File.Delete(path);
                }

                throw;
            }

            if (replacing)
            {
                File.Delete(backup);
            }

            return true;
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
