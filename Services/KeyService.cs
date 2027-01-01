using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Services;

// отдельный канал конкретного экземпляра приложения, без команд выдачи сохраненного ключа
internal sealed class KeyService(
    ConnectionRegistry registry,
    Func<CancellationToken, Task<bool>> confirm,
    TimeProvider clock,
    Func<string, CancellationToken, Task<KeyProblem>>? restore = null,
    Func<string, CancellationToken, Task>? refresh = null) {
    private Guid ticket;
    private long issued;

    public async Task RunAsync(Stream stream, CancellationToken stopping) {
        byte[] header = new byte[KeyTransport.HeaderSize];
        try {
            Task reading = stream.ReadExactlyAsync(header, stopping).AsTask();
            while (!stopping.IsCancellationRequested) {
                await reading;
                KeyAction action = (KeyAction)header[0];
                Guid token = new(header.AsSpan(1, 16));
                int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(17));
                bool custom = action is KeyAction.SaveProvider or KeyAction.RemoveProvider or KeyAction.RestoreProvider;
                int limit = custom ? KeyTransport.Maximum + KeyProviderEdit.MaxMetadata + 1 : KeyTransport.Maximum;
                if (size > limit || !Enum.IsDefined(action)) {
                    return;
                }
                if (action == KeyAction.Open && size == 0 && token == Guid.Empty) {
                    ticket = Guid.Empty;
                    issued = clock.GetTimestamp();
                    reading = stream.ReadExactlyAsync(header, stopping).AsTask();
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    cancel.CancelAfter(TimeSpan.FromSeconds(60));
                    Task<bool> check = confirm(cancel.Token);
                    if (await Task.WhenAny(check, reading) == reading) {
                        await cancel.CancelAsync();
                    }
                    bool allowed;
                    try {
                        allowed = await check && !cancel.IsCancellationRequested && !reading.IsCompleted;
                    } catch (OperationCanceledException) {
                        allowed = false;
                    }
                    if (allowed) {
                        ticket = Guid.NewGuid();
                    }
                    await ReplyAsync(stream, allowed ? Describe(KeyOutcome.Opened) : KeyReceipt.Denied, stopping);
                    continue;
                }
                if (action is KeyAction.RestoreCloud or KeyAction.RestoreSber && size == 0) {
                    string provider = action == KeyAction.RestoreCloud ? "cloudru" : "sber";
                    reading = stream.ReadExactlyAsync(header, stopping).AsTask();
                    KeyReceipt receipt = await RestoreAsync(provider, token, reading, stopping);
                    await ReplyAsync(stream, receipt, stopping);
                    continue;
                }
                if (action == KeyAction.Close && size == 0) {
                    ticket = Guid.Empty;
                } else {
                    byte[] bytes = new byte[size];
                    KeyReceipt response;
                    string? provider = null;
                    try {
                        await stream.ReadExactlyAsync(bytes, stopping);
                        response = custom ? ChangeProvider(action, token, bytes, out provider) : Change(action, token, bytes);
                    } finally {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                    if (action == KeyAction.RestoreProvider && provider is not null) {
                        reading = stream.ReadExactlyAsync(header, stopping).AsTask();
                        response = await RestoreAsync(provider, token, reading, stopping);
                        await ReplyAsync(stream, response, stopping);
                        continue;
                    }
                    if (action == KeyAction.SaveProvider && response.Outcome == KeyOutcome.Saved &&
                        refresh is not null && provider is not null) {
                        await refresh(provider, stopping);
                    }
                    await ReplyAsync(stream, response, stopping);
                }
                reading = stream.ReadExactlyAsync(header, stopping).AsTask();
            }
        } catch (Exception) {
            // разрыв или повреждение закрывает управление ключами, служба чатов остается доступна
        } finally {
            ticket = Guid.Empty;
            CryptographicOperations.ZeroMemory(header);
            stream.Dispose();
        }
    }

    private bool Authorized(Guid token) {
        return token != Guid.Empty && ticket == token && clock.GetElapsedTime(issued) < KeyTransport.Lifetime;
    }

    // отдельное подтверждение доступно только для известной записи с отказом macOS
    private KeySlot Inspect(string provider, out KeyProblem problem) {
        KeySlot slot = registry.InspectSlot(provider, out problem);
        if (restore is not null && slot == KeySlot.Unavailable && registry.Configured(provider) &&
            problem is { Stage: KeyStage.Read, Status: -25293 or -25308 }) {
            problem = problem with { Stage = KeyStage.Approval };
        }
        return slot;
    }

    private async Task<KeyReceipt> RestoreAsync(
        string provider,
        Guid token,
        Task incoming,
        CancellationToken stopping) {
        if (!Authorized(token) || restore is null || incoming.IsCompleted) {
            ticket = Guid.Empty;
            return KeyReceipt.Denied;
        }
        Guid? revision = registry.Revision(provider);
        Inspect(provider, out KeyProblem previous);
        if (revision is null || previous.Stage != KeyStage.Approval) {
            return Describe(KeyOutcome.Changed);
        }

        // пока владелец отвечает, другие подключения продолжают работать
        TimeSpan left = KeyTransport.Lifetime - clock.GetElapsedTime(issued);
        if (left <= TimeSpan.Zero || incoming.IsCompleted) {
            ticket = Guid.Empty;
            return KeyReceipt.Denied;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(left < TimeSpan.FromSeconds(60) ? left : TimeSpan.FromSeconds(60));
        KeyProblem response;
        try {
            Task<KeyProblem> prompt = restore(provider, timeout.Token);
            if (await Task.WhenAny(prompt, incoming) == incoming) {
                await timeout.CancelAsync();
            }
            response = await prompt;
        } catch (Exception) {
            response = new(KeyStage.Access);
        }
        if (incoming.IsCompleted || timeout.IsCancellationRequested || !Authorized(token)) {
            ticket = Guid.Empty;
            return KeyReceipt.Denied;
        }

        // разовое разрешение для диалога не гарантирует чтение основной службой
        lock (registry.Gate) {
            KeyReceipt current = Describe(KeyOutcome.AccessFailed);
            if (registry.Revision(provider) != revision) {
                return current with { Outcome = KeyOutcome.Changed };
            }
            KeyProviderEntry? custom = current.Providers?.SingleOrDefault(item => item.Id == provider);
            KeySlot slot = custom?.Slot ?? (provider == "cloudru" ? current.Cloud : current.Sber);
            KeyProblem problem = custom?.Problem ?? (provider == "cloudru" ? current.CloudProblem : current.SberProblem);
            if (response.Status == -128) {
                return current with { Outcome = KeyOutcome.AccessCancelled };
            }
            if (response.Stage != KeyStage.None) {
                if (response.Status != 0 && problem.Stage == KeyStage.Approval) {
                    var denied = new KeyProblem(KeyStage.Approval, response.Status);
                    if (custom is not null) {
                        return Describe(KeyOutcome.AccessFailed, provider, denied);
                    }
                    return provider == "cloudru" ? current with { CloudProblem = denied } : current with { SberProblem = denied };
                }
                return current;
            }
            if (slot == KeySlot.Stored) {
                return current with { Outcome = KeyOutcome.Restored };
            }
            return problem.Stage == KeyStage.Approval ? current with { Outcome = KeyOutcome.TemporaryAccess } : current;
        }
    }

    private KeyReceipt ChangeProvider(KeyAction action, Guid token, byte[] bytes, out string? provider) {
        provider = null;
        lock (registry.Gate) {
            if (!Authorized(token)) {
                ticket = Guid.Empty;
                return KeyReceipt.Denied;
            }
            int separator = Array.IndexOf(bytes, (byte)0);
            if (separator is < 1 or > KeyProviderEdit.MaxMetadata ||
                KeyProviderEdit.Parse(bytes.AsSpan(0, separator)) is not KeyProviderEdit edit) {
                return Describe(KeyOutcome.Invalid);
            }
            int length = bytes.Length - separator - 1;
            if (action == KeyAction.RestoreProvider) {
                if (length != 0 || edit.Config is not null || edit.Id is not string id ||
                    !KeyProviderConfig.IsCustom(id) || edit.Revision is null || registry.Revision(id) != edit.Revision) {
                    return Describe(KeyOutcome.Changed);
                }
                provider = id;
                return KeyReceipt.Denied;
            }
            if (length > KeyTransport.Maximum || bytes.AsSpan(separator + 1).ContainsAnyExceptInRange((byte)0, (byte)127)) {
                return Describe(KeyOutcome.Invalid);
            }
            try {
                string key = Encoding.ASCII.GetString(bytes, separator + 1, length);
                KeyOutcome outcome = registry.EditProvider(edit, key, action == KeyAction.RemoveProvider, out string id);
                provider = id;
                return Describe(outcome);
            } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) {
                // у неудачной новой записи еще нет карточки в списке
                KeyProblem failure = error is KeyStorageException storage ? storage.Problem : new KeyProblem(KeyStage.Settings);
                return Describe(KeyOutcome.Failed) with { OperationProblem = failure };
            }
        }
    }

    private KeyReceipt Change(KeyAction action, Guid token, byte[] value) {
        lock (registry.Gate) {
            if (!Authorized(token)) {
                ticket = Guid.Empty;
                return KeyReceipt.Denied;
            }
            string? provider = action switch {
                KeyAction.AddCloud or KeyAction.ReplaceCloud or KeyAction.RemoveCloud => "cloudru",
                KeyAction.AddSber or KeyAction.ReplaceSber or KeyAction.RemoveSber => "sber",
                _ => null
            };
            if (provider is null) {
                ticket = Guid.Empty;
                return KeyReceipt.Denied;
            }
            bool remove = action is KeyAction.RemoveCloud or KeyAction.RemoveSber;
            bool add = action is KeyAction.AddCloud or KeyAction.AddSber;
            KeySlot slot = registry.InspectSlot(provider, out KeyProblem problem);
            if (slot != (add ? KeySlot.Empty : KeySlot.Stored)) {
                return Describe(KeyOutcome.Changed, provider, problem);
            }
            if (remove != (value.Length == 0) || value.Any(b => b > 127)) {
                return Describe(KeyOutcome.Invalid);
            }
            try {
                if (remove) {
                    registry.RemoveKey(provider);
                } else {
                    string key = Encoding.ASCII.GetString(value);
                    if (!CloudCredential.IsValid(key)) {
                        return Describe(KeyOutcome.Invalid);
                    }
                    registry.ReplaceKey(provider, key);
                }
            } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) {
                KeyProblem failure = error is KeyStorageException storage ? storage.Problem
                    : new KeyProblem(remove ? KeyStage.Delete : add ? KeyStage.Add : KeyStage.Update);
                return Describe(KeyOutcome.Failed, provider, failure);
            }
            // подтверждаем запись только после повторного чтения этой редакции
            KeyReceipt result = Describe(KeyOutcome.Saved);
            KeySlot actual = provider == "cloudru" ? result.Cloud : result.Sber;
            KeySlot expected = remove ? KeySlot.Empty : KeySlot.Stored;
            return actual == expected ? result : result with { Outcome = KeyOutcome.Failed };
        }
    }

    private KeyReceipt Describe(KeyOutcome outcome, string? provider = null, KeyProblem problem = default) {
        KeySlot cloud = Inspect("cloudru", out KeyProblem cloudProblem);
        KeySlot sber = Inspect("sber", out KeyProblem sberProblem);
        if (problem.Stage != KeyStage.None) {
            if (provider == "cloudru") {
                cloudProblem = problem;
            } else if (provider == "sber") {
                sberProblem = problem;
            }
        }
        var entries = new List<KeyProviderEntry>();
        foreach ((string id, ProviderBinding binding) in registry.CustomBindings()) {
            KeySlot slot = Inspect(id, out KeyProblem issue);
            if (id == provider && problem.Stage != KeyStage.None) {
                issue = problem;
            }
            entries.Add(new KeyProviderEntry(id, binding.Revision, binding.Custom!, slot, issue));
        }
        return new(outcome, cloud, sber, cloudProblem, sberProblem, entries.Count == 0 ? null : entries.ToArray());
    }

    private async Task ReplyAsync(Stream stream, KeyReceipt receipt, CancellationToken stopping) {
        byte[] extra = receipt.Providers is null ? [] : JsonSerializer.SerializeToUtf8Bytes(receipt.Providers);
        byte[] reply = new byte[KeyReceipt.Size + extra.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(KeyReceipt.LengthOffset), checked((ushort)extra.Length));
        extra.CopyTo(reply, KeyReceipt.Size);
        reply[0] = (byte)receipt.Outcome;
        ticket.TryWriteBytes(reply.AsSpan(1));
        reply[17] = (byte)receipt.Cloud;
        reply[18] = (byte)receipt.Sber;
        receipt.CloudProblem.Write(reply.AsSpan(KeyReceipt.CloudProblemOffset));
        receipt.SberProblem.Write(reply.AsSpan(KeyReceipt.SberProblemOffset));
        receipt.OperationProblem.Write(reply.AsSpan(KeyReceipt.ProblemOffset));
        try {
            await stream.WriteAsync(reply, stopping);
        } finally {
            CryptographicOperations.ZeroMemory(reply);
        }
    }
}
