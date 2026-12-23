namespace PS2IsoManager.Models;

public enum TransferPhase
{
    Preparing,
    Allocating,
    Writing,
    Verifying,
    Finishing
}

/// <summary>
/// Progress of one transfer. <see cref="BytesDone"/> counts within the current
/// phase, so it runs from 0 to <see cref="BytesTotal"/> once while writing and
/// once more while verifying.
/// </summary>
public readonly record struct TransferProgress(
    TransferPhase Phase,
    long BytesDone,
    long BytesTotal,
    int Part = 0,
    int PartCount = 0);
