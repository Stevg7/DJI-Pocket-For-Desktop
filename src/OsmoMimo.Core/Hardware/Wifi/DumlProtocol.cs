using System.Buffers.Binary;
using System.Text;

namespace OsmoMimo.Core.Hardware.Wifi;

/// <summary>
/// DJI DUML checksums (reflected CRC-8 / CRC-16) and UDP transport framing verified
/// against Osmo Pocket 3 regression vectors (adapted from Kaze-for-DJI / dji-remote, MIT).
/// </summary>
public static class DjiCrc
{
    public static byte ComputeCrc8(ReadOnlySpan<byte> data, byte initial = 0x77, byte poly = 0x8C)
    {
        byte crc = initial;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x01) != 0 ? (byte)((crc >> 1) ^ poly) : (byte)(crc >> 1);
        }
        return crc;
    }

    public static ushort ComputeCrc16(ReadOnlySpan<byte> data, ushort initial = 0x3692, ushort poly = 0x8408)
    {
        ushort crc = initial;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x0001) != 0 ? (ushort)((crc >> 1) ^ poly) : (ushort)(crc >> 1);
        }
        return crc;
    }
}

public readonly record struct DumlFrame(
    ushort Route,
    ushort Id,
    byte Flags,
    byte CommandSet,
    byte CommandId,
    byte[] Payload);

public static class DumlCodec
{
    public const byte Sof = 0x55;
    public const int MinFrameLength = 13;

    public static byte[] Encode(ushort target, ushort id, byte flags, byte cmdSet, byte cmdId, ReadOnlySpan<byte> payload)
    {
        int totalLen = MinFrameLength + payload.Length;
        if (totalLen > 0x03FF)
            throw new ArgumentOutOfRangeException(nameof(payload), $"DUML frame exceeds 10-bit max length (1023): {totalLen}");

        var buf = new byte[totalLen];
        buf[0] = Sof;
        buf[1] = (byte)(totalLen & 0xFF);
        buf[2] = (byte)((1 << 2) | ((totalLen >> 8) & 0x03)); // version = 1
        buf[3] = DjiCrc.ComputeCrc8(buf.AsSpan(0, 3));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), target);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), id);
        buf[8] = flags;
        buf[9] = cmdSet;
        buf[10] = cmdId;
        payload.CopyTo(buf.AsSpan(11));
        ushort crc16 = DjiCrc.ComputeCrc16(buf.AsSpan(0, totalLen - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(totalLen - 2, 2), crc16);
        return buf;
    }

    public static byte[] EncodeCommand(
        byte cmdSet,
        byte cmdId,
        ReadOnlySpan<byte> payload,
        byte receiverType = 0x01,
        byte receiverId = 0,
        byte cmdType = 2,
        ushort id = 0x8000,
        byte sender = 0x02)
    {
        ushort target = (ushort)(sender | (((receiverId << 5) | receiverType) << 8));
        byte flags = (byte)(cmdType << 5);
        return Encode(target, id, flags, cmdSet, cmdId, payload);
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out DumlFrame frame)
    {
        frame = default;
        if (data.Length < MinFrameLength || data[0] != Sof) return false;
        int packed = data[1] | (data[2] << 8);
        int len = packed & 0x03FF;
        int ver = data[2] >> 2;
        if (ver != 1 || len != data.Length) return false;
        if (DjiCrc.ComputeCrc8(data[..3]) != data[3]) return false;
        int bodyEnd = len - 2;
        ushort expectedCrc = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(bodyEnd, 2));
        if (DjiCrc.ComputeCrc16(data[..bodyEnd]) != expectedCrc) return false;
        frame = new DumlFrame(
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)),
            data[8],
            data[9],
            data[10],
            data.Slice(11, bodyEnd - 11).ToArray());
        return true;
    }

    /// <summary>Scans a datagram byte-by-byte for all CRC-valid DUML v1 frames.</summary>
    public static List<DumlFrame> Scan(ReadOnlySpan<byte> raw)
    {
        var list = new List<DumlFrame>();
        for (int i = 0; i + MinFrameLength <= raw.Length; i++)
        {
            if (raw[i] != Sof) continue;
            int len = (raw[i + 1] | (raw[i + 2] << 8)) & 0x03FF;
            int ver = raw[i + 2] >> 2;
            if (ver != 1 || len < MinFrameLength || i + len > raw.Length) continue;
            if (DjiCrc.ComputeCrc8(raw.Slice(i, 3)) != raw[i + 3]) continue;
            int bodyEnd = i + len - 2;
            ushort crc = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(bodyEnd, 2));
            if (DjiCrc.ComputeCrc16(raw.Slice(i, len - 2)) != crc) continue;
            list.Add(new DumlFrame(
                BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(i + 4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(i + 6, 2)),
                raw[i + 8],
                raw[i + 9],
                raw[i + 10],
                raw.Slice(i + 11, bodyEnd - (i + 11)).ToArray()));
        }
        return list;
    }

    public static byte[]? FindReply(IReadOnlyList<byte[]> datagrams, byte cmdSet, byte cmdId)
    {
        foreach (var dg in datagrams)
        {
            var span = dg.AsSpan();
            int idx = 0;
            while (idx + 11 <= span.Length)
            {
                if (span[idx] != Sof) { idx++; continue; }
                int len = (span[idx + 1] | (span[idx + 2] << 8)) & 0x03FF;
                if (len < MinFrameLength || idx + len > span.Length) { idx++; continue; }
                if (DjiCrc.ComputeCrc8(span.Slice(idx, 3)) != span[idx + 3]) { idx++; continue; }
                if (span[idx + 9] == cmdSet && span[idx + 10] == cmdId)
                {
                    int plLen = len - MinFrameLength;
                    if (plLen > 0) return span.Slice(idx + 11, plLen).ToArray();
                }
                idx += len;
            }
        }
        return null;
    }

    public static string RunSelfTest()
    {
        var errs = new List<string>();
        void Check(string name, byte[] actual, string expectedHex)
        {
            string act = Convert.ToHexString(actual);
            if (!string.Equals(act, expectedHex, StringComparison.OrdinalIgnoreCase))
                errs.Add($"{name}: got {act}, exp {expectedHex}");
        }

        // Frozen CRC vectors
        byte c8a = DjiCrc.ComputeCrc8(Convert.FromHexString("550F04"));
        if (c8a != 0xA2) errs.Add($"crc8_wake: got {c8a:X2}, exp A2");
        byte c8b = DjiCrc.ComputeCrc8(Convert.FromHexString("553304"));
        if (c8b != 0xC2) errs.Add($"crc8_pair: got {c8b:X2}, exp C2");
        ushort c16a = DjiCrc.ComputeCrc16(Convert.FromHexString("550F04A202F02B8040002B0400"));
        if (c16a != 0x4024) errs.Add($"crc16_wake: got {c16a:X4}, exp 4024");
        ushort c16b = DjiCrc.ComputeCrc16(Convert.FromHexString("550F04A202073412400D026162"));
        if (c16b != 0x339B) errs.Add($"crc16_meta: got {c16b:X4}, exp 339B");

        // Frozen DUML encode/decode vector
        Check("duml_wake",
            Encode(0xF002, 0x802B, 0x40, 0x00, 0x2B, Convert.FromHexString("0400")),
            "550F04A202F02B8040002B04002440");

        if (!TryDecode(Convert.FromHexString("550F04A202F02B8040002B04002440"), out var dec)
            || dec.Route != 0xF002 || dec.Id != 0x802B || dec.Flags != 0x40
            || dec.CommandSet != 0x00 || dec.CommandId != 0x2B)
            errs.Add("duml_decode_wake failed");

        if (TryDecode(Convert.FromHexString("550F04A202F02B8040002B05002440"), out _))
            errs.Add("corrupt_frame_not_rejected");

        // Frozen transport vectors
        Check("udp_hdr", DumlTransportHeader.Encode(0x05, 34, 0x1234, 0x5678), "2A803412785605A7");
        Check("ack_win", DumlAckWindow.Encode(0x1111, 0x2222, 0x3333, 0x4444), "1111111100000000222222220000000033334444000000000000");
        Check("rt_hdr", DumlRoutingHeader.Encode(0x5678, 0x1234, 0x9A), "34127856000000009A010000");

        return errs.Count == 0 ? "PASS (all 10 Pocket 3 protocol vectors matched)" : "FAIL: " + string.Join("; ", errs);
    }
}

public readonly record struct DumlTransportFields(int TotalLength, ushort SessionId, ushort Sequence, byte PacketType, byte Checksum);

public static class DumlTransportHeader
{
    public static byte[] Encode(byte packetType, int payloadLength, ushort sessionId, ushort sequence)
    {
        int total = 8 + payloadLength;
        ushort word0 = (ushort)((1 << 15) | (total & 0x3FFF));
        var b = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), word0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), sessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4, 2), sequence);
        b[6] = packetType;
        byte x = 0;
        for (int i = 0; i < 7; i++) x ^= b[i];
        b[7] = x;
        return b;
    }

    public static bool TryDecode(ReadOnlySpan<byte> datagram, out DumlTransportFields fields)
    {
        fields = default;
        if (datagram.Length < 8) return false;
        fields = new DumlTransportFields(
            BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(0, 2)) & 0x3FFF,
            BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(2, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(4, 2)),
            datagram[6],
            datagram[7]);
        return true;
    }
}

public static class DumlAckWindow
{
    public static byte[] Encode(ushort rxType2Seq, ushort rxType3Seq, ushort peerAckedTxSeq, ushort lastTxSeq)
    {
        var b = new byte[26];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), rxType2Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), rxType2Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8, 2), rxType3Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10, 2), rxType3Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(16, 2), peerAckedTxSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(18, 2), lastTxSeq);
        return b;
    }
}

public static class DumlRoutingHeader
{
    public static byte[] Encode(ushort sequence, ushort peerAck, int commandCounter, bool drone = false)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), peerAck);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), sequence);
        b[8] = (byte)(commandCounter & 0xFF);
        b[9] = 0x01;
        b[10] = (byte)(drone ? 0x60 : 0x00);
        return b;
    }
}

public static class DjiPayloads
{
    public const string DefaultIdentifier = "284ae5b8d76b3375a04a6417ad71bea3";

    public static byte[] PackString(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        if (utf8.Length > 255) throw new ArgumentOutOfRangeException(nameof(value));
        var b = new byte[1 + utf8.Length];
        b[0] = (byte)utf8.Length;
        utf8.CopyTo(b, 1);
        return b;
    }

    public static byte[] BuildSetPairingPinFrame(string pin = "osmo", string identifier = DefaultIdentifier, ushort msgId = 0x8092)
    {
        var p1 = PackString(identifier);
        var p2 = PackString(pin);
        var payload = new byte[p1.Length + p2.Length];
        p1.CopyTo(payload, 0);
        p2.CopyTo(payload, p1.Length);
        return DumlCodec.Encode(0x0702, msgId, 0x40, 0x07, 0x45, payload);
    }

    public static readonly byte[] AppDeviceInfo = BuildAppDeviceInfo();
    public static readonly byte[] AppPresence = Convert.FromHexString("170046237C415050000000000002");
    public static readonly byte[] GimbalHeartbeat = { 0x01, 0x04, 0x05 };
    public static readonly byte[] GimbalInit = { 0x05, 0xFF, 0xFF, 0xFF, 0xFF };

    private static byte[] BuildAppDeviceInfo()
    {
        var b = new byte[62];
        b[1] = (byte)'A';
        b[2] = (byte)'P';
        b[3] = (byte)'P';
        b[41] = 0x02;
        b[50] = 0x02;
        b[51] = 0x08;
        return b;
    }

    public static byte[] BuildHandshakePayload(ushort baseSeq)
    {
        var b = Convert.FromHexString("000064006400c005140000640000019001c005140000640014006400c00514000064000101040102");
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), baseSeq);
        return b;
    }
}
