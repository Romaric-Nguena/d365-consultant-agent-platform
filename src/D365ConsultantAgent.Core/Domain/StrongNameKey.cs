using System.Security.Cryptography;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Generates a strong-name key file (.snk). Dataverse refuses an unsigned plugin assembly
/// on the classic registration path (« Public assembly must have public key token » —
/// observed on a real environment, 19/07/2026), so the scaffolded project must be signed.
/// The .snk format is a CAPI PRIVATEKEYBLOB; it is built here from RSA parameters so the
/// generation works on Windows and on Linux alike (the MCP server runs on Linux in Azure).
/// </summary>
public static class StrongNameKey
{
    /// <summary>Creates a 2048-bit key in the .snk (CAPI PRIVATEKEYBLOB) format.</summary>
    public static byte[] Create()
    {
        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(includePrivateParameters: true);

        // PUBLICKEYSTRUC + RSAPUBKEY, then the components in LITTLE-endian order.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)0x07);            // bType = PRIVATEKEYBLOB
        writer.Write((byte)0x02);            // bVersion = 2
        writer.Write((short)0);              // reserved
        writer.Write((uint)0x00002400);      // aiKeyAlg = CALG_RSA_SIGN
        writer.Write((uint)0x32415352);      // magic = "RSA2"
        writer.Write((uint)(p.Modulus!.Length * 8));
        writer.Write(ToUInt32(p.Exponent!));
        WriteReversed(writer, p.Modulus);
        WriteReversed(writer, p.P!);
        WriteReversed(writer, p.Q!);
        WriteReversed(writer, p.DP!);
        WriteReversed(writer, p.DQ!);
        WriteReversed(writer, p.InverseQ!);
        WriteReversed(writer, p.D!);
        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteReversed(BinaryWriter writer, byte[] value)
    {
        var reversed = (byte[])value.Clone();
        Array.Reverse(reversed);
        writer.Write(reversed);
    }

    private static uint ToUInt32(byte[] bigEndian)
    {
        uint result = 0;
        foreach (var b in bigEndian)
        {
            result = (result << 8) | b;
        }

        return result;
    }
}
