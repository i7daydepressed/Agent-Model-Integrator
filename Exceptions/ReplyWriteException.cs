namespace Ami.Exceptions;

internal sealed class ReplyWriteException(Exception inner) : IOException("downstream_write", inner);
