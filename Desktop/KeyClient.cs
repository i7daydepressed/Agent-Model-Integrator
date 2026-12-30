using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Desktop;

// один диалог на процесс службы, никакой очереди из отложенных правок
internal sealed class KeyClient(Stream stream) : IDisposable {
    private readonly Lock gate = new();
    private Guid ticket;
    private bool busy;
    private bool closed;
    private int generation;

    public async Task<KeyReceipt> RequestAsync(KeyAction action, string value = "") {
        int current;
        lock (gate) {
            bool opening = action == KeyAction.Open;
            if (busy || closed || opening != (ticket == Guid.Empty) || action == KeyAction.Close) {
                return KeyReceipt.Denied;
            }
            if (value.Length > KeyTransport.Maximum || value.Any(c => c > 127)) {
                throw new InvalidDataException();
            }
            busy = true;
            current = generation;
            try {
                Send(action, value);
                value = "";
            } catch {
                Dispose();
                return KeyReceipt.Denied;
            }
        }

        byte[] reply = new byte[KeyReceipt.Size];
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            lock (gate) {
                if (current != generation || closed) {
                    return KeyReceipt.Denied;
                }
                var outcome = (KeyOutcome)reply[0];
                var id = new Guid(reply.AsSpan(1, 16));
                var cloud = (KeySlot)reply[17];
                var sber = (KeySlot)reply[18];
                if (outcome == KeyOutcome.Denied || !Enum.IsDefined(outcome) || !Enum.IsDefined(cloud) ||
                    !Enum.IsDefined(sber) || id == Guid.Empty ||
                    (action == KeyAction.Open ? outcome != KeyOutcome.Opened : ticket != id)) {
                    ticket = Guid.Empty;
                    return KeyReceipt.Denied;
                }
                ticket = id;
                KeyProblem cloudProblem = KeyProblem.Read(reply.AsSpan(KeyReceipt.CloudProblemOffset));
                KeyProblem sberProblem = KeyProblem.Read(reply.AsSpan(KeyReceipt.SberProblemOffset));
                return new(outcome, cloud, sber, cloudProblem, sberProblem);
            }
        } catch (Exception) {
            Dispose();
            return KeyReceipt.Denied;
        } finally {
            CryptographicOperations.ZeroMemory(reply);
            lock (gate) {
                busy = false;
            }
        }
    }

    public void Revoke() {
        lock (gate) {
            if (ticket == Guid.Empty && !busy) {
                return;
            }
            generation++;
            ticket = Guid.Empty;
            if (!closed) {
                try {
                    Send(KeyAction.Close, "");
                } catch {
                    Dispose();
                }
            }
        }
    }

    private void Send(KeyAction action, string value) {
        byte[] frame = new byte[KeyTransport.HeaderSize + value.Length];
        try {
            frame[0] = (byte)action;
            ticket.TryWriteBytes(frame.AsSpan(1));
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(17), (ushort)value.Length);
            Encoding.ASCII.GetBytes(value, frame.AsSpan(KeyTransport.HeaderSize));
            stream.Write(frame);
        } finally {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    public void Dispose() {
        lock (gate) {
            closed = true;
            ticket = Guid.Empty;
            stream.Dispose();
        }
    }
}
