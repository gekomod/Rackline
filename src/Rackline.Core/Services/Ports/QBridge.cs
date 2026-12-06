namespace Rackline.Services.Ports;

/// <summary>RFC 4363 PortList bit strings: bridge port 1 = most significant bit of the first byte.</summary>
public static class QBridge
{
    public static byte[] SetBit(byte[] portList, int bridgePort, bool on)
    {
        var byteIndex = (bridgePort - 1) / 8;
        var result = new byte[Math.Max(portList.Length, byteIndex + 1)];
        Array.Copy(portList, result, portList.Length);
        var mask = (byte)(0x80 >> ((bridgePort - 1) % 8));
        result[byteIndex] = on ? (byte)(result[byteIndex] | mask) : (byte)(result[byteIndex] & ~mask);
        return result;
    }

    public static bool GetBit(byte[] portList, int bridgePort)
    {
        var byteIndex = (bridgePort - 1) / 8;
        return byteIndex < portList.Length && (portList[byteIndex] & (0x80 >> ((bridgePort - 1) % 8))) != 0;
    }
}
