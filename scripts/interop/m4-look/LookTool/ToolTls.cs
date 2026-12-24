namespace TsubasaSharp.Look.Tool;

/// <summary>Builds a self-contained TLS 1.3 ServerHello for the local loopback mock site only.</summary>
internal static class ToolTls
{
    public static byte[] ServerHello(ushort suite = 0x1301, ushort group = 0x11ec, int keyShareLength = 1120, int sessionIdLength = 0)
    {
        var extensions = new List<byte>();
        AddU16(extensions, 0x002b);
        AddU16(extensions, 2);
        AddU16(extensions, 0x0304);
        AddU16(extensions, 0x0033);
        AddU16(extensions, (ushort)(4 + keyShareLength));
        AddU16(extensions, group);
        AddU16(extensions, (ushort)keyShareLength);
        for (int i = 0; i < keyShareLength; i++)
            extensions.Add(unchecked((byte)(i * 7 + 3)));

        var body = new List<byte>();
        AddU16(body, 0x0303);
        for (int i = 0; i < 32; i++)
            body.Add(unchecked((byte)(0x30 + i)));
        body.Add((byte)sessionIdLength);
        for (int i = 0; i < sessionIdLength; i++)
            body.Add(unchecked((byte)(0xa0 + i)));
        AddU16(body, suite);
        body.Add(0);
        AddU16(body, (ushort)extensions.Count);
        body.AddRange(extensions);

        var message = new List<byte> { 0x02, (byte)(body.Count >> 16), (byte)(body.Count >> 8), (byte)body.Count };
        message.AddRange(body);
        return message.ToArray();
    }

    private static void AddU16(List<byte> buffer, ushort value)
    {
        buffer.Add((byte)(value >> 8));
        buffer.Add((byte)value);
    }
}
