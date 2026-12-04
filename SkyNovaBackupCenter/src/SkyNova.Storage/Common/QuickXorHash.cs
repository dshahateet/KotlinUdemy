using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SkyNova.Storage;

/// <summary>
/// Microsoft's QuickXorHash (used by OneDrive / SharePoint, exposed as <c>file.hashes.quickXorHash</c>).
/// 160-bit state; byte <c>i</c> of the input is XOR-ed into the state rotated left by <c>(11 * i) mod 160</c> bits;
/// finally the 64-bit little-endian input length is XOR-ed into the last 8 bytes. Result is usually rendered as Base64.
/// Port of Microsoft's published reference implementation.
/// </summary>
public sealed class QuickXorHash : HashAlgorithm
{
    private const int BitsInLastCell = 32;
    private const int Shift = 11;
    private const int WidthInBits = 160;

    private readonly ulong[] _data = new ulong[(WidthInBits - 1) / 64 + 1];
    private long _lengthSoFar;
    private int _shiftSoFar;

    public QuickXorHash()
    {
        HashSizeValue = WidthInBits;
        Initialize();
    }

    /// <summary>Computes the Base64 QuickXorHash of a buffer.</summary>
    public static string HashToBase64(ReadOnlySpan<byte> data)
    {
        using var h = new QuickXorHash();
        h.Append(data);
        return Convert.ToBase64String(h.GetCurrentHash());
    }

    public override void Initialize()
    {
        Array.Clear(_data);
        _shiftSoFar = 0;
        _lengthSoFar = 0;
    }

    /// <summary>Feeds data incrementally (equivalent to TransformBlock).</summary>
    public void Append(ReadOnlySpan<byte> data) => HashCore(data);

    /// <summary>Returns the hash of the data appended so far without resetting the state.</summary>
    public byte[] GetCurrentHash()
    {
        var rgb = new byte[(WidthInBits - 1) / 8 + 1];
        for (var i = 0; i < _data.Length - 1; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(rgb.AsSpan(i * 8, 8), _data[i]);
        Span<byte> last = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(last, _data[^1]);
        last[..(rgb.Length - (_data.Length - 1) * 8)].CopyTo(rgb.AsSpan((_data.Length - 1) * 8));

        Span<byte> lengthBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, _lengthSoFar);
        for (var i = 0; i < lengthBytes.Length; i++)
            rgb[WidthInBits / 8 - lengthBytes.Length + i] ^= lengthBytes[i];
        return rgb;
    }

    protected override void HashCore(byte[] array, int ibStart, int cbSize) => HashCore(array.AsSpan(ibStart, cbSize));

    protected override void HashCore(ReadOnlySpan<byte> source)
    {
        unchecked
        {
            var cbSize = source.Length;
            var currentShift = _shiftSoFar;
            var vectorArrayIndex = currentShift / 64;
            var vectorOffset = currentShift % 64;
            var iterations = Math.Min(cbSize, WidthInBits);

            for (var i = 0; i < iterations; i++)
            {
                var isLastCell = vectorArrayIndex == _data.Length - 1;
                var bitsInVectorCell = isLastCell ? BitsInLastCell : 64;

                if (vectorOffset <= bitsInVectorCell - 8)
                {
                    for (var j = i; j < cbSize; j += WidthInBits)
                        _data[vectorArrayIndex] ^= (ulong)source[j] << vectorOffset;
                }
                else
                {
                    var index1 = vectorArrayIndex;
                    var index2 = isLastCell ? 0 : vectorArrayIndex + 1;
                    var low = bitsInVectorCell - vectorOffset;
                    byte xored = 0;
                    for (var j = i; j < cbSize; j += WidthInBits)
                        xored ^= source[j];
                    _data[index1] ^= (ulong)xored << vectorOffset;
                    _data[index2] ^= (ulong)xored >> low;
                }

                vectorOffset += Shift;
                while (vectorOffset >= bitsInVectorCell)
                {
                    vectorArrayIndex = isLastCell ? 0 : vectorArrayIndex + 1;
                    vectorOffset -= bitsInVectorCell;
                }
            }

            _shiftSoFar = (int)((_shiftSoFar + (long)Shift * (cbSize % WidthInBits)) % WidthInBits);
            _lengthSoFar += cbSize;
        }
    }

    protected override byte[] HashFinal() => GetCurrentHash();
}
