namespace Shiny.UniversalHubs;

/// <summary>
/// How far a <see cref="HubFile"/> has got
/// </summary>
/// <param name="BytesPerSecond">The average rate so far</param>
/// <param name="BytesToTransfer">The file's size, when known</param>
/// <param name="BytesTransferred">How much has moved</param>
public sealed record HubTransferProgress(long BytesPerSecond, long? BytesToTransfer, long BytesTransferred)
{
    /// <summary>
    /// 0 to 1, when the size is known
    /// </summary>
    public double? Fraction => this.BytesToTransfer is > 0 ? (double)this.BytesTransferred / this.BytesToTransfer.Value : null;
}
