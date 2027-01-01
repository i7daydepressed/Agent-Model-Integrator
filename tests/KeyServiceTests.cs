using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Services;

namespace Ami.Tests;

internal static class KeyServiceTests {
    private const int HeaderSize = 19;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly ModelIdentity Cloud = new("cloudru", "shared");
    private static readonly ModelIdentity Sber = new("sber", "shared");
    private static readonly KeyReceipt OpenEmpty = new(KeyOutcome.Opened, KeySlot.Empty, KeySlot.Empty);
    private static readonly KeyReceipt BothSaved = new(KeyOutcome.Saved, KeySlot.Stored, KeySlot.Stored);

    public static async Task RunAsync() {
        if (OperatingSystem.IsWindows()) {
            return;
        }

        Require(KeyTransport.HeaderSize == HeaderSize && KeyTransport.Maximum == 8192, "изменен формат канала ключей");
        var directory = Directory.CreateTempSubdirectory("ami-keys-");
        try {
            var store = new ConnectionSettingsStore(directory.FullName);
            var vault = new MemoryVault();
            var registry = new ConnectionRegistry(vault, store);
            var clock = new SearchClock();
            await CheckAuthorizationAsync(directory.FullName, registry, clock);
            await CheckChangesAsync(directory.FullName, registry, vault, clock);
            await CheckFramesAsync(directory.FullName, registry, clock);
            await CheckFailuresAsync(directory.FullName, registry, vault, clock);
            await CheckRestoreAsync(directory.FullName);
            await CheckUnavailableAsync(directory.FullName, registry, vault, clock);
            Console.WriteLine("PASS: канал ключей, отмена, срок доступа, две записи и отказ сохранения");
        } finally {
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckAuthorizationAsync(string directory, ConnectionRegistry registry, SearchClock clock) {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0;
        Task<bool> Confirm(CancellationToken cancellation) {
            int current = Interlocked.Increment(ref prompts);
            if (current == 2) {
                started.SetResult(cancellation);
                return late.Task;
            }
            return Task.FromResult(current != 1);
        }

        var service = new KeyService(registry, Confirm, clock);
        await WithChannelAsync(directory, service, async client => {
            await ExchangeAsync(client, KeyAction.AddCloud, Guid.Empty, "fixture-before", KeyReceipt.Denied);
            await ExchangeAsync(client, KeyAction.SaveProvider, Guid.Empty, "{}\0fixture-before", KeyReceipt.Denied);
            await ExchangeAsync(client, KeyAction.AddSber, Guid.NewGuid(), "fixture-before", KeyReceipt.Denied);
            Require(prompts == 0, "правка не должна инициировать проверку");
            await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", KeyReceipt.Denied);

            // закрытие во время проверки, успешный результат приходит уже после отмены
            await SendAsync(client, KeyAction.Open, Guid.Empty, "");
            CancellationToken pending = await started.Task.WaitAsync(Timeout);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = pending.Register(() => cancelled.TrySetResult());
            try {
                await SendAsync(client, KeyAction.Close, Guid.Empty, "");
                await cancelled.Task.WaitAsync(Timeout);
            } finally {
                late.TrySetResult(true);
            }
            await ReceiveAsync(client, Guid.Empty, KeyReceipt.Denied);

            Guid first = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            await SendAsync(client, KeyAction.Close, Guid.Empty, "");
            await ExchangeAsync(client, KeyAction.AddCloud, first, "fixture-closed", KeyReceipt.Denied);
            Guid second = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            Require(second != first, "после закрытия нужен новый допуск");
            await ExchangeAsync(client, KeyAction.AddCloud, first, "fixture-old", KeyReceipt.Denied);
            await ExchangeAsync(client, KeyAction.AddCloud, second, "fixture-reset", KeyReceipt.Denied);
            Require(prompts == 4 && !registry.Configured("cloudru") && !registry.Configured("sber"),
                "отклоненные операции изменили состояние");
        });
    }

    private static async Task CheckChangesAsync(
        string directory,
        ConnectionRegistry registry,
        MemoryVault vault,
        SearchClock clock) {
        var service = new KeyService(registry, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, service, async client => {
            Guid id = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            var invalid = OpenEmpty with { Outcome = KeyOutcome.Invalid };
            foreach (string value in new[] { "", "abc\n", "a\0b", "a\u00ffb" }) {
                await ExchangeAsync(client, KeyAction.AddCloud, id, value, invalid);
            }

            // в последнем тике действует допуск, на самой границе требуется новая проверка
            TimeSpan tick = TimeSpan.FromTicks(1);
            clock.Advance(KeyTransport.Lifetime - tick);
            string maximum = new('x', KeyTransport.Maximum);
            var cloudOnly = new KeyReceipt(KeyOutcome.Saved, KeySlot.Stored, KeySlot.Empty);
            await ExchangeAsync(client, KeyAction.AddCloud, id, maximum, cloudOnly);
            clock.Advance(tick);
            await ExchangeAsync(client, KeyAction.RemoveCloud, id, "", KeyReceipt.Denied);
            Guid original = registry.Revision("cloudru")!.Value;
            Require(registry.ReadKey("cloudru", original) == maximum, "изменена запись после истечения срока");

            var reopened = cloudOnly with { Outcome = KeyOutcome.Opened };
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", reopened);
            Require(ticket != id, "повторное использование истекшего допуска");
            var changed = cloudOnly with { Outcome = KeyOutcome.Changed };
            await ExchangeAsync(client, KeyAction.AddCloud, ticket, "fixture-duplicate", changed);
            await ExchangeAsync(client, KeyAction.ReplaceSber, ticket, "fixture-absent", changed);
            await ExchangeAsync(client, KeyAction.AddSber, ticket, "fixture-sber", BothSaved);
            await ExchangeAsync(client, KeyAction.RemoveCloud, ticket, "x", BothSaved with { Outcome = KeyOutcome.Invalid });
            await CheckRollbackAsync(client, ticket, registry, vault, directory);

            registry.SetSearch(Cloud, true);
            registry.SetSearch(Sber, true);
            Guid peer = registry.Revision("sber")!.Value;
            Guid grant = registry.SearchGrant(Sber)!.Value;
            Require(registry.RecordProbe(Cloud, original, true) && registry.RecordProbe(Sber, peer, true),
                "учебные подключения недоступны");
            await ExchangeAsync(client, KeyAction.ReplaceCloud, ticket, "fixture-new", BothSaved);
            Guid revision = registry.Revision("cloudru")!.Value;
            Require(revision != original && registry.ReadKey("cloudru", revision) == "fixture-new" &&
                registry.ReadKey("cloudru", original) is null && !registry.AccessVerified(Cloud) &&
                registry.SearchGrant(Cloud) is null, "замена не сбросила прежний доступ");
            Require(registry.ReadKey("sber", peer) == "fixture-sber" && registry.SearchGrant(Sber) == grant &&
                registry.AccessVerified(Sber), "замена затронула другое подключение");

            await ExchangeAsync(client, KeyAction.ReplaceSber, ticket, "fixture-other", BothSaved);
            Require(registry.Revision("sber") != peer && registry.SearchGrant(Sber) is null &&
                !registry.AccessVerified(Sber), "прежнее разрешение второго подключения сохранилось");
            await ExchangeAsync(client, KeyAction.RemoveSber, ticket, "", cloudOnly);
            await ExchangeAsync(client, KeyAction.RemoveCloud, ticket, "", OpenEmpty with { Outcome = KeyOutcome.Saved });
            Require(vault.Read("cloudru") is null && vault.Read("sber") is null, "записи остались в хранилище");
        });
    }

    private static async Task CheckRollbackAsync(
        Stream client,
        Guid ticket,
        ConnectionRegistry registry,
        MemoryVault vault,
        string directory) {
        string path = Path.Combine(directory, "connections.json");
        string settings = File.ReadAllText(path);
        string? original = vault.Read("sber");
        Guid? revision = registry.Revision("sber");
        Require(!settings.Contains("fixture-", StringComparison.Ordinal), "в настройках есть значение ключа");

        vault.Locked = true;
        var locked = new KeyReceipt(KeyOutcome.Changed, KeySlot.Unavailable, KeySlot.Unavailable,
            new(KeyStage.Read), new(KeyStage.Read));
        await ExchangeAsync(client, KeyAction.RemoveSber, ticket, "", locked);
        vault.Locked = false;

        // вместо файла подставляем каталог, проверяем откат уже выполненной записи
        var failed = BothSaved with { Outcome = KeyOutcome.Failed, SberProblem = new(KeyStage.Settings) };
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        try {
            await ExchangeAsync(client, KeyAction.ReplaceSber, ticket, "fixture-failed", failed);
            await ExchangeAsync(client, KeyAction.RemoveSber, ticket, "", failed);
        } finally {
            Directory.Delete(path);
            File.Move(path + ".saved", path);
        }
        Require(vault.Read("sber") == original && registry.Revision("sber") == revision &&
            File.ReadAllText(path) == settings, "отказ записи нарушил согласованность");
    }

    private static async Task CheckFailuresAsync(
        string directory,
        ConnectionRegistry registry,
        MemoryVault vault,
        SearchClock clock) {
        var service = new KeyService(registry, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, service, async client => {
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            vault.NextWriteError = new KeyStorageException(KeyStage.Add, -34018);
            var config = new KeyProviderConfig("Test", "https://third.example/v1/", null);
            string body = System.Text.Json.JsonSerializer.Serialize(new KeyProviderEdit(null, null, config));
            var extra = OpenEmpty with { Outcome = KeyOutcome.Failed, OperationProblem = new(KeyStage.Add, -34018) };
            await ExchangeAsync(client, KeyAction.SaveProvider, ticket, body + "\0fixture-denied", extra);
            Require(registry.CustomBindings().Count == 0, "лишнее подключение после отказа");
            vault.NextWriteError = new KeyStorageException(KeyStage.Add, -34018);
            var failed = OpenEmpty with { Outcome = KeyOutcome.Failed, CloudProblem = new(KeyStage.Add, -34018) };
            await ExchangeAsync(client, KeyAction.AddCloud, ticket, "fixture-denied", failed);
            Require(vault.Read("cloudru") is null && !registry.Configured("cloudru"), "не ожидали записи");
        });

        string verify = Path.Combine(directory, "verify");
        Directory.CreateDirectory(verify);
        var delayed = new MemoryVault { LockAfterWrite = true };
        var written = new ConnectionRegistry(delayed, new ConnectionSettingsStore(verify));
        var check = new KeyService(written, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, check, async client => {
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            var failed = new KeyReceipt(KeyOutcome.Failed, KeySlot.Unavailable, KeySlot.Unavailable,
                new(KeyStage.Read), new(KeyStage.Read));
            await ExchangeAsync(client, KeyAction.AddCloud, ticket, "fixture-verify", failed);
            delayed.Locked = false;
            Require(written.InspectSlot("cloudru", out _) == KeySlot.Stored, "нельзя подтвердить запись до чтения");
        });

        string target = Path.Combine(directory, "rollback");
        Directory.CreateDirectory(target);
        var broken = new MemoryVault { DeleteError = new KeyStorageException(KeyStage.Delete, -25308) };
        var blocked = new ConnectionRegistry(broken, new ConnectionSettingsStore(target));
        Directory.CreateDirectory(Path.Combine(target, "connections.json"));
        var recovery = new KeyService(blocked, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, recovery, async client => {
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            var failed = new KeyReceipt(KeyOutcome.Failed, KeySlot.Empty, KeySlot.Unavailable,
                default, new(KeyStage.Recovery, -25308));
            await ExchangeAsync(client, KeyAction.AddSber, ticket, "fixture-recovery", failed);
            Require(!blocked.Configured("sber"), "восстановление не завершилось");
        });
    }

    private static async Task CheckRestoreAsync(string directory) {
        string state = Directory.CreateDirectory(Path.Combine(directory, "restore")).FullName;
        var vault = new MemoryVault();
        var registry = new ConnectionRegistry(vault, new ConnectionSettingsStore(state));
        registry.ReplaceKey("cloudru", "fixture-original");
        registry.ReplaceKey("sber", "fixture-peer");
        string? cloud = vault.Read("cloudru");
        string? sber = vault.Read("sber");
        vault.DeniedProvider = "cloudru";
        var clock = new SearchClock();
        int count = 0;
        var pending = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<KeyProblem> ConfirmAccess(string provider, CancellationToken stop) {
            Require(provider == vault.DeniedProvider, "запрос без отказа связки");
            switch (++count) {
                case 1:
                    return new(KeyStage.Read, -128);
                case 2:
                    return new(KeyStage.Read, -25293);
                case 3:
                    return default;
                case 4:
                    pending.SetResult(stop);
                    await Task.Delay(Timeout, stop);
                    return default;
                default:
                    vault.DeniedProvider = null;
                    return default;
            }
        }

        var service = new KeyService(registry, _ => Task.FromResult(true), clock, ConfirmAccess);
        var unavailable = new KeyReceipt(KeyOutcome.Opened, KeySlot.Unavailable, KeySlot.Stored,
            new(KeyStage.Approval, -25293));
        await WithChannelAsync(directory, service, async client => {
            await ExchangeAsync(client, KeyAction.RestoreCloud, Guid.Empty, "", KeyReceipt.Denied);
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", unavailable);
            await ExchangeAsync(client, KeyAction.RestoreSber, ticket, "", unavailable with { Outcome = KeyOutcome.Changed });
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "x", KeyReceipt.Denied);
            ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", unavailable);
            clock.Advance(KeyTransport.Lifetime);
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "", KeyReceipt.Denied);
            Require(count == 0, "лишний системный запрос");
            ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", unavailable);
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "",
                unavailable with { Outcome = KeyOutcome.AccessCancelled });
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "",
                unavailable with { Outcome = KeyOutcome.AccessFailed });
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "",
                unavailable with { Outcome = KeyOutcome.TemporaryAccess });
            await SendAsync(client, KeyAction.RestoreCloud, ticket, "");
            CancellationToken cancel = await pending.Task.WaitAsync(Timeout);
            Require(registry.InspectSlot("sber", out _) == KeySlot.Stored, "заблокирован соседний ключ");
            await SendAsync(client, KeyAction.Close, Guid.Empty, "");
            await ReceiveAsync(client, ticket, KeyReceipt.Denied);
            Require(cancel.IsCancellationRequested, "запрос остался после закрытия окна");
            ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", unavailable);
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "", BothSaved with { Outcome = KeyOutcome.Restored });
            Require(count == 5 && vault.Read("cloudru") == cloud && vault.Read("sber") == sber,
                "восстановление изменило ключи");
            vault.DeniedProvider = "sber";
            var peer = new KeyReceipt(KeyOutcome.Opened, KeySlot.Stored, KeySlot.Unavailable,
                default, new(KeyStage.Approval, -25293));
            ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", peer);
            await ExchangeAsync(client, KeyAction.RestoreCloud, ticket, "", peer with { Outcome = KeyOutcome.Changed });
            await ExchangeAsync(client, KeyAction.RestoreSber, ticket, "", BothSaved with { Outcome = KeyOutcome.Restored });
            Require(count == 6 && vault.Read("sber") == sber, "запрос не дошел до второго провайдера");
        });
    }

    private static async Task CheckUnavailableAsync(
        string directory,
        ConnectionRegistry registry,
        MemoryVault vault,
        SearchClock clock) {
        // в хранилище есть запись, которой нет в настройках этого подключения
        vault.Write("cloudru", "fixture-unknown");
        var service = new KeyService(registry, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, service, async client => {
            var unavailable = new KeyReceipt(KeyOutcome.Opened, KeySlot.Unavailable, KeySlot.Empty, new(KeyStage.Conflict));
            Guid id = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", unavailable);
            var changed = unavailable with { Outcome = KeyOutcome.Changed };
            await ExchangeAsync(client, KeyAction.AddCloud, id, "fixture-rejected", changed);
            await ExchangeAsync(client, KeyAction.RemoveCloud, id, "", changed);
            Require(vault.Read("cloudru") == "fixture-unknown", "затронута неизвестная запись");
        });
    }

    private static async Task CheckFramesAsync(string directory, ConnectionRegistry registry, SearchClock clock) {
        var interrupted = new KeyService(registry, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, interrupted, async client => {
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            await client.WriteAsync(Header(KeyAction.AddSber, ticket, 10));
            await client.WriteAsync("abc"u8.ToArray());
            client.Dispose();
        });
        Require(!registry.Configured("sber"), "неполный ключ попал в настройки");

        var service = new KeyService(registry, _ => Task.FromResult(true), clock);
        await WithChannelAsync(directory, service, async client => {
            Guid ticket = await ExchangeAsync(client, KeyAction.Open, Guid.Empty, "", OpenEmpty);
            byte[] header = Header(KeyAction.AddCloud, ticket, KeyTransport.Maximum + 1);
            await client.WriteAsync(header);
            int count = await client.ReadAsync(new byte[1]).AsTask().WaitAsync(Timeout);
            Require(count == 0 && !registry.Configured("cloudru"), "нарушена граница размера кадра");
        });
    }

    // временный двусторонний канал для проверки байтов протокола без системного диалога
    private static async Task WithChannelAsync(string directory, KeyService service, Func<Stream, Task> check) {
        string name = Path.Combine(directory, "channel");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task accepting = server.WaitForConnectionAsync(stop.Token);
        await client.ConnectAsync(stop.Token);
        await accepting;
        Task running = service.RunAsync(server, stop.Token);
        try {
            await check(client);
        } finally {
            client.Dispose();
            await running.WaitAsync(Timeout);
        }
    }

    private static byte[] Header(KeyAction action, Guid ticket, int length) {
        byte[] header = new byte[HeaderSize];
        header[0] = (byte)action;
        ticket.TryWriteBytes(header.AsSpan(1, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(17), checked((ushort)length));
        return header;
    }

    private static async Task SendAsync(Stream client, KeyAction action, Guid ticket, string value) {
        byte[] data = Encoding.Latin1.GetBytes(value);
        await client.WriteAsync(Header(action, ticket, data.Length));
        if (data.Length > 0) {
            await client.WriteAsync(data);
        }
    }

    private static async Task<Guid> ExchangeAsync(
        Stream client,
        KeyAction action,
        Guid ticket,
        string value,
        KeyReceipt expected) {
        await SendAsync(client, action, ticket, value);
        return await ReceiveAsync(client, ticket, expected);
    }

    private static async Task<Guid> ReceiveAsync(Stream client, Guid ticket, KeyReceipt expected) {
        byte[] reply = new byte[KeyReceipt.Size];
        await client.ReadExactlyAsync(reply).AsTask().WaitAsync(Timeout);
        var received = new KeyReceipt((KeyOutcome)reply[0], (KeySlot)reply[17], (KeySlot)reply[18],
            new((KeyStage)reply[19], BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(20))),
            new((KeyStage)reply[24], BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(25))),
            OperationProblem: KeyProblem.Read(reply.AsSpan(KeyReceipt.ProblemOffset)));
        Require(BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(KeyReceipt.LengthOffset)) == 0, "лишнее описание записи");
        var actual = new Guid(reply.AsSpan(1, 16));
        bool correct = expected.Outcome switch {
            KeyOutcome.Opened => actual != Guid.Empty,
            KeyOutcome.Denied => actual == Guid.Empty,
            _ => actual == ticket
        };
        Require(correct, "неверный идентификатор допуска");
        Require(received == expected, $"ответ канала ключей {received.Outcome}, ожидался {expected.Outcome}");
        return actual;
    }

    private static void Require(bool condition, string message) {
        if (!condition) {
            throw new InvalidOperationException(message);
        }
    }
}
