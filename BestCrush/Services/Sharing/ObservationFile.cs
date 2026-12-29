using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace BestCrush.Services.Sharing;

internal record FilePreview(string Fingerprint,Observation[] Rows);

internal static class ObservationFile
{
    internal const int Limit=64*1024*1024;
    private const int MaxExpanded=256*1024*1024;
    private const string StorageKey="bestcrush.share.signer.v1";
    private static readonly byte[] Magic="BestCrush/1"u8.ToArray();
    private const int SignatureSize=64;
    internal static async Task<ECDsa> Signer()
    {
        var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var stored=await SecureStorage.Default.GetAsync(StorageKey);
            if(stored==null) await SecureStorage.Default.SetAsync(StorageKey,Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
            else key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored),out _);
            return key;
        }
        catch { key.Dispose(); throw; }
    }
    private static AesGcm Cipher(string password,byte[] salt)
    {
        var key=Rfc2898DeriveBytes.Pbkdf2(password,salt,600000,HashAlgorithmName.SHA256,32);
        try { return new AesGcm(key,16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    internal static string Fingerprint(ECDsa signer)=>Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()))[..24];

    internal static async Task<byte[]> Pack(ECDsa signer,IAsyncEnumerable<Observation[]> rows,string password)
    {
        using var buffer=new MemoryStream();
        using(var compressor=new BrotliStream(buffer,CompressionLevel.Fastest,true))
        {
            using var json=new Utf8JsonWriter(compressor);
            json.WriteStartArray();
            await foreach(var batch in rows)
            {
                foreach(var row in batch) JsonSerializer.Serialize(json,row);
                json.Flush();
                if(json.BytesCommitted>MaxExpanded || buffer.Length>Limit) throw new InvalidDataException();
            }
            json.WriteEndArray();
        }
        var body=buffer.ToArray();
        using var output=new MemoryStream();
        using var writer=new BinaryWriter(output);
        writer.Write(Magic);
        var pub=signer.ExportSubjectPublicKeyInfo();
        writer.Write(pub.Length);
        writer.Write(pub);
        writer.Write(password.Length>0);
        if(password.Length>0)
        {
            byte[] salt=RandomNumberGenerator.GetBytes(16),nonce=RandomNumberGenerator.GetBytes(12);
            byte[] tag=new byte[16],encrypted=new byte[body.Length];
            using var cipher=Cipher(password,salt);
            cipher.Encrypt(nonce,body,encrypted,tag);
            writer.Write(salt);writer.Write(nonce);writer.Write(tag);writer.Write(encrypted);
        }
        else writer.Write(body);
        writer.Write(signer.SignData(output.GetBuffer().AsSpan(0,(int)output.Length),HashAlgorithmName.SHA256));
        if(output.Length>Limit) throw new InvalidDataException();
        return output.ToArray();
    }
    internal static FilePreview Unpack(byte[] bytes,string password)
    {
        if(bytes.Length>Limit || bytes.Length<SignatureSize+Magic.Length) throw new InvalidDataException();
        using var input=new MemoryStream(bytes,0,bytes.Length-SignatureSize,false);
        using var reader=new BinaryReader(input);
        if(!reader.ReadBytes(Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException();
        var length=reader.ReadInt32();
        if(length is <=0 or >512) throw new InvalidDataException();
        using var signer=ECDsa.Create();
        signer.ImportSubjectPublicKeyInfo(reader.ReadBytes(length),out var used);
        if(used!=length || signer.KeySize!=256 ||
            !signer.VerifyData(bytes.AsSpan(0,bytes.Length-SignatureSize),bytes.AsSpan(bytes.Length-SignatureSize),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        byte[] body;
        if(reader.ReadBoolean())
        {
            using var cipher=Cipher(password,reader.ReadBytes(16));
            var nonce=reader.ReadBytes(12);var tag=reader.ReadBytes(16);
            var crypt=reader.ReadBytes((int)(input.Length-input.Position));
            body=new byte[crypt.Length];
            cipher.Decrypt(nonce,crypt,tag,body);
        }
        else body=reader.ReadBytes((int)(input.Length-input.Position));
        using var uncompressed=new BrotliStream(new MemoryStream(body),CompressionMode.Decompress);
        using var result=new MemoryStream();
        var buffer=new byte[65536];
        int n;
        while((n=uncompressed.Read(buffer))>0)
        {
            if(result.Length+n>MaxExpanded) throw new InvalidDataException();
            result.Write(buffer,0,n);
        }
        result.Position=0;
        var rows=JsonSerializer.Deserialize<Observation[]>(result) ?? throw new InvalidDataException();
        if(rows.Any(x=>x==null || !x.Valid(0))) throw new InvalidDataException();
        return new(Fingerprint(signer),rows);
    }
}
