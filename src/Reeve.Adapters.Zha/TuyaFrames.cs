using System.Buffers.Binary;

namespace Reeve.Adapters.Zha;

internal sealed record TuyaReport(int Dp, int DataType, byte[] Data)
{
    public double? Number => DataType switch
    {
        TuyaFrames.Value when Data.Length == 4 => BinaryPrimitives.ReadInt32BigEndian(Data),
        TuyaFrames.Bool or TuyaFrames.Enum or TuyaFrames.Bitmap when Data.Length is > 0 and <= 4 => Data.Aggregate(0L, (number, next) => number << 8 | next),
        _ => null,
    };
}

internal static class TuyaFrames
{
    public const int Request = 0x00;
    public const int Query = 0x03;
    public const int Time = 0x24;
    public const int Connection = 0x25;

    public const int Raw = 0;
    public const int Bool = 1;
    public const int Value = 2;
    public const int Enum = 4;
    public const int Bitmap = 5;

    private const int TimeLength = 8;
    private const byte Connected = 1;

    private static readonly DateTimeOffset Millennium = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static bool IsReport(int command) => command is 0x01 or 0x02 or 0x05 or 0x06 or 0x0A;

    public static IReadOnlyList<TuyaReport>? Read(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2) return null;
        var reports = new List<TuyaReport>();
        var rest = payload[2..];
        while (rest.Length > 0)
        {
            if (rest.Length < 4) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
            if (rest.Length < 4 + length) return null;
            reports.Add(new TuyaReport(rest[0], rest[1], rest.Slice(4, length).ToArray()));
            rest = rest[(4 + length)..];
        }
        return reports;
    }

    public static byte[] Set(ushort sequence, int dp, int dataType, double value)
    {
        byte[] data = dataType switch
        {
            Bool or Enum => [checked((byte)value)],
            Value => new byte[4],
            _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "This type of datapoint cannot be set."),
        };
        if (dataType == Value) BinaryPrimitives.WriteInt32BigEndian(data, checked((int)value));
        return [(byte)sequence, (byte)(sequence >> 8), (byte)dp, (byte)dataType, 0, (byte)data.Length, .. data];
    }

    public static byte[] TimeAnswer(DateTimeOffset now, TimeZoneInfo zone, int epoch)
    {
        var start = epoch == 2000 ? Millennium : DateTimeOffset.UnixEpoch;
        var seconds = (long)(now - start).TotalSeconds;
        var answer = new byte[2 + TimeLength];
        answer[0] = TimeLength;
        BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(2), (uint)seconds);
        BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(6), (uint)(seconds + (long)zone.GetUtcOffset(now).TotalSeconds));
        return answer;
    }

    public static byte[] ConnectionAnswer(ReadOnlySpan<byte> request) => [request[0], request[1], Connected];
}
