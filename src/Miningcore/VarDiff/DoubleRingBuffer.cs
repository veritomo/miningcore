namespace Miningcore.VarDiff;

/// <summary>
/// Fixed-capacity ring buffer of <see cref="double"/> values with allocation-free push and sum.
/// </summary>
public sealed class DoubleRingBuffer
{
    private readonly double[] buffer;
    private int nextIndex;

    public DoubleRingBuffer(int capacity)
    {
        if(capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));

        buffer = new double[capacity];
    }

    public int Size { get; private set; }

    public void PushBack(double value)
    {
        buffer[nextIndex] = value;
        nextIndex = (nextIndex + 1) % buffer.Length;

        if(Size < buffer.Length)
            Size++;
    }

    public double Sum()
    {
        var total = 0d;
        for(var i = 0; i < Size; i++)
            total += buffer[i];

        return total;
    }

    public void Clear()
    {
        Size = 0;
        nextIndex = 0;
    }
}
