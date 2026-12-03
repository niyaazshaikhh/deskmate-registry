using System.Buffers.Binary;

namespace DeskMate.Providers.OpenAiRealtime;

/// <summary>Streaming 16 kHz to 24 kHz mono PCM16 conversion with a fixed fractional-sample delay.</summary>
internal sealed class Pcm16Upsampler
{
    private int _pendingLowByte = -1;
    private short? _previousSample;
    private bool _emitTwo;

    public byte[] Convert(ReadOnlySpan<byte> input)
    {
        var sampleCount = (input.Length + (_pendingLowByte >= 0 ? 1 : 0)) / 2;
        var output = new byte[(sampleCount * 3 + (_emitTwo ? 1 : 0)) / 2 * sizeof(short)];
        var offset = 0;

        foreach (var value in input)
        {
            if (_pendingLowByte < 0)
            {
                _pendingLowByte = value;
                continue;
            }

            var current = unchecked((short)(_pendingLowByte | (value << 8)));
            _pendingLowByte = -1;
            var previous = _previousSample ?? current;

            // Consecutive intervals emit at 2/3, then at 1/3 and 1. Keep that phase across chunks.
            var interpolated = _emitTwo ? (2 * previous + current) / 3 : (previous + 2 * current) / 3;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(offset), (short)interpolated);
            offset += sizeof(short);
            if (_emitTwo)
            {
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(offset), current);
                offset += sizeof(short);
            }

            _previousSample = current;
            _emitTwo = !_emitTwo;
        }

        return output;
    }
}
