using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

const int MaximumHybridClrDllBytes = 67_108_863;

var compactJson = new JsonSerializerOptions
{
    WriteIndented = false,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

var indentedJson = new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

static bool IsAllowedUnicastIpv4(IPAddress address, out bool isLoopback)
{
    isLoopback = false;
    if (address.AddressFamily != AddressFamily.InterNetwork) return false;
    var b = address.GetAddressBytes();
    if (b[0] == 0) return false;
    if (b[0] == 127)
    {
        if (b[1] == 0 && b[2] == 0 && b[3] == 1)
        {
            isLoopback = true;
            return true;
        }
        return false;
    }
    if (b[0] == 169 && b[1] == 254) return false;
    if (b[0] >= 224) return false;
    return true;
}

static IPAddress ParseCanonicalIpv4(string raw, string name)
{
    if (!IPAddress.TryParse(raw, out var address) ||
        address.AddressFamily != AddressFamily.InterNetwork ||
        !string.Equals(address.ToString(), raw, StringComparison.Ordinal))
    {
        throw new ArgumentException($"{name} must be a canonical IPv4 address: {raw}");
    }
    return address;
}

static void ValidateClientAddress(string mode, string clientAddress)
{
    var address = ParseCanonicalIpv4(clientAddress, "clientAddress");
    if (!IsAllowedUnicastIpv4(address, out var isLoopback))
        throw new ArgumentException($"clientAddress must be a valid unicast IPv4 address (public, private, CGNAT, or 127.0.0.1): {clientAddress}");
    if (string.Equals(mode, "usb", StringComparison.Ordinal))
    {
        if (!isLoopback)
            throw new ArgumentException($"USB mode requires loopback address 127.0.0.1, got: {clientAddress}");
        return;
    }
    if (string.Equals(mode, "lan", StringComparison.Ordinal))
    {
        return;
    }
    throw new ArgumentException($"Unsupported mode '{mode}'. Expected 'lan' or 'usb'.");
}

static void ValidateChannelApkUrl(Uri url)
{
    if (!string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) ||
        url.Port != 44089 ||
        url.UserInfo.Length != 0 ||
        url.Query.Length != 0 ||
        url.Fragment.Length != 0 ||
        !string.Equals(url.AbsolutePath, "/client-updates/releases/huanghun-local-4.2.apk", StringComparison.Ordinal))
    {
        throw new ArgumentException($"Unsupported channel APK URL: {url}");
    }
    var address = ParseCanonicalIpv4(url.Host, "publicApkUrl host");
    if (!IsAllowedUnicastIpv4(address, out _))
    {
        throw new ArgumentException($"Channel APK URL host must be a valid unicast IPv4 address or 127.0.0.1: {url.Host}");
    }
}

static string Sha256FileHex(string path, bool lower)
{
    using var stream = File.OpenRead(path);
    var hex = Convert.ToHexString(SHA256.HashData(stream));
    return lower ? hex.ToLowerInvariant() : hex;
}

static RSA LoadPublicKey(string publicKeyJsonPath)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(publicKeyJsonPath, Encoding.UTF8));
    var root = doc.RootElement;
    var parameters = new RSAParameters
    {
        Modulus = Convert.FromBase64String(root.GetProperty("rsa_modulus").GetString()!),
        Exponent = Convert.FromBase64String(root.GetProperty("rsa_exponent").GetString()!)
    };
    var rsa = RSA.Create();
    rsa.ImportParameters(parameters);
    return rsa;
}

static (byte[] ManifestBytes, byte[] SignatureBytes, string ManifestJson) VerifyChannelFile(string channelPath, string publicKeyJsonPath)
{
    using var envDoc = JsonDocument.Parse(File.ReadAllText(channelPath, Encoding.UTF8));
    var env = envDoc.RootElement;
    if (env.GetProperty("schema_version").GetInt32() != 1 ||
        !string.Equals(env.GetProperty("algorithm").GetString(), "RSA-SHA256-PKCS1", StringComparison.Ordinal))
    {
        throw new InvalidDataException("Unexpected channel signature envelope.");
    }
    var manifestBytes = Convert.FromBase64String(env.GetProperty("manifest").GetString()!);
    var sigBytes = Convert.FromBase64String(env.GetProperty("signature").GetString()!);
    using var pub = LoadPublicKey(publicKeyJsonPath);
    if (!pub.VerifyData(manifestBytes, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
    {
        throw new CryptographicException("Channel RSA-SHA256-PKCS1 signature verification failed: " + channelPath);
    }
    return (manifestBytes, sigBytes, Encoding.UTF8.GetString(manifestBytes));
}

static int Align(int value, int alignment) => checked((value + alignment - 1) / alignment * alignment);

static int RvaToFileOffset(PEHeaders headers, int rva)
{
    foreach (var sec in headers.SectionHeaders)
    {
        var span = Math.Max(sec.VirtualSize, sec.SizeOfRawData);
        if (rva >= sec.VirtualAddress && rva < sec.VirtualAddress + span)
            return sec.PointerToRawData + (rva - sec.VirtualAddress);
    }
    throw new InvalidDataException($"Unmapped RVA 0x{rva:X}");
}

static TypeDefinitionHandle? TryFindTypeDef(MetadataReader reader, string ns, string name)
{
    foreach (var handle in reader.TypeDefinitions)
    {
        var td = reader.GetTypeDefinition(handle);
        if (string.Equals(reader.GetString(td.Namespace), ns, StringComparison.Ordinal) &&
            string.Equals(reader.GetString(td.Name), name, StringComparison.Ordinal))
        {
            return handle;
        }
    }
    return null;
}

static int ReadMethodSignatureParamCount(MetadataReader reader, MethodDefinition md)
{
    var sig = reader.GetBlobReader(md.Signature);
    var header = sig.ReadSignatureHeader();
    if (header.IsGeneric) _ = sig.ReadCompressedInteger();
    return sig.ReadCompressedInteger();
}

static MethodDefinitionHandle FindMethodDef(MetadataReader reader, TypeDefinitionHandle typeHandle, string methodName, int expectedParamCount)
{
    var td = reader.GetTypeDefinition(typeHandle);
    var matches = new List<MethodDefinitionHandle>();
    foreach (var mh in td.GetMethods())
    {
        var md = reader.GetMethodDefinition(mh);
        if (string.Equals(reader.GetString(md.Name), methodName, StringComparison.Ordinal) &&
            ReadMethodSignatureParamCount(reader, md) == expectedParamCount)
        {
            matches.Add(mh);
        }
    }
    if (matches.Count != 1)
        throw new InvalidOperationException($"Expected exactly 1 method '{methodName}' ({expectedParamCount} params), found {matches.Count}.");
    return matches[0];
}

static (int HeaderSize, int ByteLength) ReadCompressedUInt(ReadOnlySpan<byte> data, int offset)
{
    var b0 = data[offset];
    if ((b0 & 0x80) == 0) return (1, b0);
    if ((b0 & 0xC0) == 0x80) return (2, ((b0 & 0x3F) << 8) | data[offset + 1]);
    if ((b0 & 0xE0) == 0xC0)
        return (4, ((b0 & 0x1F) << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    throw new InvalidDataException($"Invalid ECMA-335 compressed integer at #US offset 0x{offset:X}");
}

static bool IsUserStringReferencedOutsideGetter(PEReader pe, MetadataReader reader, MethodDefinitionHandle getterHandle, int usToken)
{
    var tokenBytes = BitConverter.GetBytes(usToken);
    foreach (var mh in reader.MethodDefinitions)
    {
        if (mh == getterHandle) continue;
        var md = reader.GetMethodDefinition(mh);
        if (md.RelativeVirtualAddress == 0 || (md.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
            continue;
        var body = pe.GetMethodBody(md.RelativeVirtualAddress);
        var il = body.GetILBytes();
        if (il is not null && il.AsSpan().IndexOf(tokenBytes) >= 0)
            return true;
    }
    return false;
}

static (MethodDefinitionHandle GetterHandle, MethodDefinition Getter, int IlFileOffset, int OldUsToken, string OldOrigin) InspectLanGetter(byte[] peBytes, PEReader pe, MetadataReader reader)
{
    var designationType = TryFindTypeDef(reader, "Douluo.Reborn.MiscGrowth", "LegacyDesignationDefinition")
        ?? throw new InvalidOperationException("Runtime assembly does not contain Douluo.Reborn.MiscGrowth.LegacyDesignationDefinition.");
    var getterHandle = FindMethodDef(reader, designationType, "get_HasRemoteImage", 0);
    var imageUrlHandle = FindMethodDef(reader, designationType, "get_ImageUrl", 0);

    var helperType = TryFindTypeDef(reader, "", "LanImageOriginRuntime")
        ?? throw new InvalidOperationException("Input Runtime assembly lacks LanImageOriginRuntime; provide a compatible LAN base APK for LAN mode.");
    var helperHandle = FindMethodDef(reader, helperType, "HasRemoteImage", 2);

    var getter = reader.GetMethodDefinition(getterHandle);
    var body = pe.GetMethodBody(getter.RelativeVirtualAddress);
    if (body.ExceptionRegions.Length != 0)
        throw new InvalidOperationException("LegacyDesignationDefinition::get_HasRemoteImage() has unexpected exception regions.");

    var il = body.GetILBytes() ?? throw new InvalidOperationException("Empty IL body.");
    var expectedImageUrlToken = MetadataTokens.GetToken(imageUrlHandle);
    var expectedHelperToken = MetadataTokens.GetToken(helperHandle);

    if (il.Length != 17 ||
        il[0] != 0x02 || // ldarg.0
        il[1] != 0x28 || // call get_ImageUrl()
        BitConverter.ToInt32(il, 2) != expectedImageUrlToken ||
        il[6] != 0x72 || // ldstr <oldOrigin>
        (BitConverter.ToInt32(il, 7) >> 24) != 0x70 ||
        il[11] != 0x28 || // call LanImageOriginRuntime::HasRemoteImage
        BitConverter.ToInt32(il, 12) != expectedHelperToken ||
        il[16] != 0x2A) // ret
    {
        throw new InvalidOperationException("LegacyDesignationDefinition::get_HasRemoteImage() does not match expected 17-byte LAN IL pattern.");
    }

    var oldUsToken = BitConverter.ToInt32(il, 7);
    var oldOrigin = reader.GetUserString(MetadataTokens.UserStringHandle(oldUsToken & 0x00FFFFFF));

    var methodFileOff = RvaToFileOffset(pe.PEHeaders, getter.RelativeVirtualAddress);
    int ilFileOff;
    var headerFlags = peBytes[methodFileOff];
    if ((headerFlags & 0x03) == 0x02)
    {
        ilFileOff = methodFileOff + 1;
    }
    else if ((headerFlags & 0x03) == 0x03)
    {
        var headerDwords = peBytes[methodFileOff + 1] >> 4;
        if (headerDwords != 3)
            throw new InvalidDataException($"Unexpected fat method header size: {headerDwords * 4} bytes.");
        ilFileOff = methodFileOff + headerDwords * 4;
    }
    else
    {
        throw new InvalidDataException($"Unexpected CLI method header flags byte: 0x{headerFlags:X2}");
    }

    if (!peBytes.AsSpan(ilFileOff, il.Length).SequenceEqual(il))
        throw new InvalidDataException("Method IL file offset verification failed.");

    return (getterHandle, getter, ilFileOff, oldUsToken, oldOrigin);
}

static byte[] PatchLanOriginInPe(byte[] source, MethodDefinitionHandle getterHandle, int ilFileOff, int oldUsToken, string oldOrigin, string targetOrigin)
{
    using var pe = new PEReader(new MemoryStream(source, writable: false));
    var reader = pe.GetMetadataReader();
    var headers = pe.PEHeaders;
    var corHeader = headers.CorHeader ?? throw new InvalidDataException("Missing CLI CorHeader.");
    var lastSection = headers.SectionHeaders[^1];
    if (lastSection.PointerToRawData + lastSection.SizeOfRawData != source.Length)
        throw new InvalidDataException("Runtime final PE section does not end at EOF.");

    var metaRva = corHeader.MetadataDirectory.RelativeVirtualAddress;
    var metaFileOff = RvaToFileOffset(headers, metaRva);
    var root = pe.GetMetadata().GetContent().ToArray();
    if (root.Length < 20 || root[0] != (byte)'B' || root[1] != (byte)'S' || root[2] != (byte)'J' || root[3] != (byte)'B')
        throw new InvalidDataException("Invalid CLI metadata root signature.");

    var verLen = BitConverter.ToInt32(root, 12);
    var cursor = Align(16 + verLen, 4);
    var streamCount = BitConverter.ToUInt16(root, cursor + 2);
    cursor += 4;
    var streams = new List<(string Name, int HeaderPos, int Offset, int Size)>(streamCount);
    for (var i = 0; i < streamCount; i++)
    {
        var hdrPos = cursor;
        var sOff = BitConverter.ToInt32(root, cursor);
        var sSize = BitConverter.ToInt32(root, cursor + 4);
        cursor += 8;
        var end = Array.IndexOf(root, (byte)0, cursor);
        if (end < 0) throw new InvalidDataException("Unterminated metadata stream name.");
        var name = Encoding.ASCII.GetString(root, cursor, end - cursor);
        cursor = Align(end + 1, 4);
        streams.Add((name, hdrPos, sOff, sSize));
    }
    var headerEnd = cursor;

    var usRow = streams.Single(s => s.Name == "#US");
    var oldUsOffset = oldUsToken & 0x00FFFFFF;
    var canScrubOldUs = !IsUserStringReferencedOutsideGetter(pe, reader, getterHandle, oldUsToken);
    int oldCharOffsetInUs = -1;
    int oldCharByteLen = 0;
    var truncateOldUs = false;
    if (canScrubOldUs && oldUsOffset > 0 && oldUsOffset < usRow.Size)
    {
        var usSpan = root.AsSpan(usRow.Offset, usRow.Size);
        var (hdrSize, byteLen) = ReadCompressedUInt(usSpan, oldUsOffset);
        if (byteLen >= 1 && oldUsOffset + hdrSize + byteLen <= usRow.Size)
        {
            var candidateCharLen = byteLen - 1;
            var decoded = Encoding.Unicode.GetString(usSpan.Slice(oldUsOffset + hdrSize, candidateCharLen));
            if (string.Equals(decoded, oldOrigin, StringComparison.Ordinal))
            {
                oldCharOffsetInUs = oldUsOffset + hdrSize;
                oldCharByteLen = candidateCharLen;
                var entryEnd = oldUsOffset + hdrSize + byteLen;
                if (usRow.Size - entryEnd < 4)
                {
                    var onlyPad = true;
                    for (var p = entryEnd; p < usRow.Size; p++)
                    {
                        if (usSpan[p] != 0) { onlyPad = false; break; }
                    }
                    truncateOldUs = onlyPad;
                }
            }
        }
    }

    var usBytes = new List<byte>(usRow.Size + 128);
    int newUsOffset;
    if (truncateOldUs)
    {
        usBytes.AddRange(root.AsSpan(usRow.Offset, oldUsOffset));
        newUsOffset = oldUsOffset;
    }
    else
    {
        usBytes.AddRange(root.AsSpan(usRow.Offset, usRow.Size));
        if (oldCharOffsetInUs >= 0)
        {
            for (var i = 0; i < oldCharByteLen; i += 2)
            {
                usBytes[oldCharOffsetInUs + i] = 0x20;
                usBytes[oldCharOffsetInUs + i + 1] = 0x00;
            }
            usBytes[oldCharOffsetInUs + oldCharByteLen] = 0x00;
        }
        newUsOffset = usRow.Size;
    }
    if (newUsOffset > 0x00FFFFFF)
        throw new InvalidOperationException($"#US heap offset 0x{newUsOffset:X} exceeds 24-bit user-string token range.");
    var newUsToken = 0x70000000 | newUsOffset;

    var utf16 = Encoding.Unicode.GetBytes(targetOrigin);
    var entryBuilder = new BlobBuilder();
    entryBuilder.WriteCompressedInteger(utf16.Length + 1);
    entryBuilder.WriteBytes(utf16);
    entryBuilder.WriteByte(targetOrigin.Any(c => c > 0x7E || c is '\u0027' or '\u002D') ? (byte)1 : (byte)0);
    usBytes.AddRange(entryBuilder.ToArray());
    while (usBytes.Count % 4 != 0) usBytes.Add(0);

    var newMetaList = new List<byte>(root.Length + 128);
    newMetaList.AddRange(root.AsSpan(0, headerEnd));
    foreach (var st in streams)
    {
        while (newMetaList.Count % 4 != 0) newMetaList.Add(0);
        var stNewOff = newMetaList.Count;
        var stPayload = st.Name == "#US" ? usBytes.ToArray() : root.AsSpan(st.Offset, st.Size).ToArray();
        newMetaList.AddRange(stPayload);
        var offBytes = BitConverter.GetBytes(stNewOff);
        var szBytes = BitConverter.GetBytes(stPayload.Length);
        for (var i = 0; i < 4; i++)
        {
            newMetaList[st.HeaderPos + i] = offBytes[i];
            newMetaList[st.HeaderPos + 4 + i] = szBytes[i];
        }
    }
    var newMeta = newMetaList.ToArray();

    // Idempotent relocation: if metadata is already in the last section, overwrite the previous relocated metadata
    // instead of growing the DLL on repeated retargets.
    var alreadyRelocated = metaRva >= lastSection.VirtualAddress;
    var baseEnd = alreadyRelocated ? metaFileOff : source.Length;
    var newMetaFileOff = Align(baseEnd, 4);
    var peHeader = headers.PEHeader ?? throw new InvalidDataException("Missing PE optional header.");
    var outputSize = Align(newMetaFileOff + newMeta.Length, peHeader.FileAlignment);
    if (outputSize > MaximumHybridClrDllBytes)
        throw new InvalidOperationException($"Patched Runtime DLL size {outputSize} exceeds HybridCLR limit {MaximumHybridClrDllBytes}.");

    var result = new byte[outputSize];
    Buffer.BlockCopy(source, 0, result, 0, baseEnd);
    if (!alreadyRelocated && oldCharOffsetInUs >= 0)
    {
        var abandonedCharOff = metaFileOff + usRow.Offset + oldCharOffsetInUs;
        for (var i = 0; i < oldCharByteLen; i += 2)
        {
            result[abandonedCharOff + i] = 0x20;
            result[abandonedCharOff + i + 1] = 0x00;
        }
        result[abandonedCharOff + oldCharByteLen] = 0x00;
    }
    Buffer.BlockCopy(newMeta, 0, result, newMetaFileOff, newMeta.Length);

    // Patch the 4-byte ldstr user-string token in-place inside get_HasRemoteImage()
    BitConverter.GetBytes(newUsToken).CopyTo(result, ilFileOff + 7);

    // Update final section header, PE optional header, and CLI CorHeader metadata directory
    var peOffset = BitConverter.ToInt32(result, 0x3C);
    var optionalOffset = peOffset + 24;
    var lastSectionHeaderOffset = optionalOffset + BitConverter.ToUInt16(result, peOffset + 20) + (headers.SectionHeaders.Length - 1) * 40;
    var newVirtualSize = newMetaFileOff + newMeta.Length - lastSection.PointerToRawData;
    BitConverter.GetBytes(newVirtualSize).CopyTo(result, lastSectionHeaderOffset + 8);
    BitConverter.GetBytes(outputSize - lastSection.PointerToRawData).CopyTo(result, lastSectionHeaderOffset + 16);
    var newChars = ((uint)lastSection.SectionCharacteristics & ~0x02000000u) | 0x40000000u;
    BitConverter.GetBytes(newChars).CopyTo(result, lastSectionHeaderOffset + 36);
    BitConverter.GetBytes(checked(peHeader.SizeOfInitializedData + outputSize - source.Length)).CopyTo(result, optionalOffset + 8);
    BitConverter.GetBytes(Align(lastSection.VirtualAddress + newVirtualSize, peHeader.SectionAlignment)).CopyTo(result, optionalOffset + 56);
    BitConverter.GetBytes(lastSection.VirtualAddress + newMetaFileOff - lastSection.PointerToRawData).CopyTo(result, headers.CorHeaderStartOffset + 8);
    BitConverter.GetBytes(newMeta.Length).CopyTo(result, headers.CorHeaderStartOffset + 12);

    // Independent read-back verification with a fresh PEReader
    using var checkPe = new PEReader(new MemoryStream(result, writable: false));
    var checkReader = checkPe.GetMetadataReader();
    foreach (var table in Enum.GetValues<TableIndex>())
    {
        if (reader.GetTableRowCount(table) != checkReader.GetTableRowCount(table) ||
            (reader.GetTableRowCount(table) != 0 && reader.GetTableRowSize(table) != checkReader.GetTableRowSize(table)))
        {
            throw new InvalidOperationException("Metadata table integrity mismatch after patching: " + table);
        }
    }
    var (_, _, _, _, verifiedOrigin) = InspectLanGetter(result, checkPe, checkReader);
    if (!string.Equals(verifiedOrigin, targetOrigin, StringComparison.Ordinal))
        throw new InvalidOperationException($"Verified Runtime origin mismatch: expected {targetOrigin}, got {verifiedOrigin}");

    return result;
}

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: keygen <keysDir> | cert-sha256 <p12Path> <passwordPath> | patch-runtime <inputDll> <outputDll> <lan|usb> <clientAddress> | sign-channel <apkPath> <privatePem> <publicKeyJson> <publicApkUrl> <outputChannelJson> <contentVersion> <versionCode> <shellApi> <protocolVersion> | verify-channel <channelJson> <publicKeyJson>");
    return 2;
}

try
{
    switch (args[0])
    {
        case "keygen":
        {
            if (args.Length != 2) throw new ArgumentException("keygen requires <keysDir>");
            var keysDir = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(keysDir);
            var privatePath = Path.Combine(keysDir, "channel-signing-private.pem");
            var publicPath = Path.Combine(keysDir, "channel-public-key.json");
            var keystorePath = Path.Combine(keysDir, "apk-signing.p12");
            var passwordPath = Path.Combine(keysDir, "apk-signing.password");
            foreach (var p in new[] { privatePath, publicPath, keystorePath, passwordPath })
            {
                if (File.Exists(p))
                    throw new InvalidOperationException("Refusing to overwrite existing key file: " + p);
            }

            var utf8NoBom = new UTF8Encoding(false);
            using (var rsa = RSA.Create(4096))
            {
                File.WriteAllText(privatePath, rsa.ExportPkcs8PrivateKeyPem() + "\n", utf8NoBom);
                var pubParams = rsa.ExportParameters(false);
                var pubObj = new Dictionary<string, object>
                {
                    ["rsa_modulus"] = Convert.ToBase64String(pubParams.Modulus!),
                    ["rsa_exponent"] = Convert.ToBase64String(pubParams.Exponent!),
                    ["key_size"] = rsa.KeySize
                };
                File.WriteAllText(publicPath, JsonSerializer.Serialize(pubObj, indentedJson) + "\n", utf8NoBom);
            }

            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
            File.WriteAllText(passwordPath, $"{password}\n{password}\n", utf8NoBom);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                keysDirectory = keysDir,
                keySize = 4096,
                publicKeyPath = publicPath
            }, compactJson));
            return 0;
        }

        case "cert-sha256":
        {
            if (args.Length != 3) throw new ArgumentException("cert-sha256 requires <p12Path> <passwordPath>");
            var p12Path = Path.GetFullPath(args[1]);
            var passwordPath = Path.GetFullPath(args[2]);
            var lines = File.ReadAllLines(passwordPath, Encoding.UTF8);
            if (lines.Length < 1 || string.IsNullOrEmpty(lines[0]))
                throw new InvalidDataException("Password file is empty: " + passwordPath);
            using var cert = new X509Certificate2(p12Path, lines[0]);
            var sha = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
            Console.WriteLine(JsonSerializer.Serialize(new { certificateSha256 = sha }, compactJson));
            return 0;
        }

        case "patch-runtime":
        {
            if (args.Length != 5) throw new ArgumentException("patch-runtime requires <inputDll> <outputDll> <lan|usb> <clientAddress>");
            var inputDll = Path.GetFullPath(args[1]);
            var outputDll = Path.GetFullPath(args[2]);
            var mode = args[3];
            var clientAddress = args[4];
            ValidateClientAddress(mode, clientAddress);
            var targetOrigin = $"http://{clientAddress}:44089";

            Directory.CreateDirectory(Path.GetDirectoryName(outputDll)!);
            var sourceBytes = File.ReadAllBytes(inputDll);
            using var pe = new PEReader(new MemoryStream(sourceBytes, writable: false));
            var reader = pe.GetMetadataReader();

            if (string.Equals(mode, "usb", StringComparison.Ordinal))
            {
                var designationType = TryFindTypeDef(reader, "Douluo.Reborn.MiscGrowth", "LegacyDesignationDefinition")
                    ?? throw new InvalidOperationException("Runtime assembly does not contain Douluo.Reborn.MiscGrowth.LegacyDesignationDefinition.");
                _ = FindMethodDef(reader, designationType, "get_HasRemoteImage", 0);
                if (TryFindTypeDef(reader, "", "LanImageOriginRuntime") is not null)
                    throw new InvalidOperationException("Input Runtime contains LanImageOriginRuntime; provide a compatible USB base APK for loopback 127.0.0.1 mode.");
                File.WriteAllBytes(outputDll, sourceBytes);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mode,
                    changed = false,
                    origin = targetOrigin,
                    bytes = sourceBytes.Length,
                    sha256 = Sha256FileHex(outputDll, lower: false)
                }, compactJson));
                return 0;
            }

            var (getterHandle, _, ilFileOff, oldUsToken, oldOrigin) = InspectLanGetter(sourceBytes, pe, reader);
            if (string.Equals(oldOrigin, targetOrigin, StringComparison.Ordinal))
            {
                File.WriteAllBytes(outputDll, sourceBytes);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mode,
                    changed = false,
                    oldOrigin,
                    origin = targetOrigin,
                    bytes = sourceBytes.Length,
                    sha256 = Sha256FileHex(outputDll, lower: false)
                }, compactJson));
                return 0;
            }

            var patchedBytes = PatchLanOriginInPe(sourceBytes, getterHandle, ilFileOff, oldUsToken, oldOrigin, targetOrigin);
            File.WriteAllBytes(outputDll, patchedBytes);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode,
                changed = true,
                oldOrigin,
                origin = targetOrigin,
                bytes = patchedBytes.Length,
                sha256 = Sha256FileHex(outputDll, lower: false)
            }, compactJson));
            return 0;
        }

        case "sign-channel":
        {
            if (args.Length != 10)
                throw new ArgumentException("sign-channel requires <apkPath> <privatePem> <publicKeyJson> <publicApkUrl> <outputChannelJson> <contentVersion> <versionCode> <shellApi> <protocolVersion>");
            var apkPath = Path.GetFullPath(args[1]);
            var privatePem = Path.GetFullPath(args[2]);
            var publicKeyJson = Path.GetFullPath(args[3]);
            var publicUrl = new Uri(args[4], UriKind.Absolute);
            ValidateChannelApkUrl(publicUrl);
            var outputPath = Path.GetFullPath(args[5]);
            var contentVersion = args[6];
            var versionCode = int.Parse(args[7]);
            var shellApi = int.Parse(args[8]);
            var protocolVersion = int.Parse(args[9]);

            var apkInfo = new FileInfo(apkPath);
            var apkSize = apkInfo.Length;
            var apkSha256 = Sha256FileHex(apkPath, lower: true);

            var manifestObj = new Dictionary<string, object>
            {
                ["schema_version"] = 2,
                ["update_type"] = "apk_update",
                ["force"] = false,
                ["content_version"] = contentVersion,
                ["shell_api"] = shellApi,
                ["protocol_version"] = protocolVersion,
                ["apk_url"] = publicUrl.AbsoluteUri,
                ["apk_sha256"] = apkSha256,
                ["apk_size"] = apkSize,
                ["apk_version_code"] = versionCode,
                ["files"] = Array.Empty<object>()
            };
            var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj, compactJson));

            using var signer = RSA.Create();
            signer.ImportFromPem(File.ReadAllText(privatePem, Encoding.UTF8));
            var signature = signer.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            var envelope = new Dictionary<string, object>
            {
                ["schema_version"] = 1,
                ["algorithm"] = "RSA-SHA256-PKCS1",
                ["manifest"] = Convert.ToBase64String(manifestBytes),
                ["signature"] = Convert.ToBase64String(signature)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, JsonSerializer.Serialize(envelope, compactJson), new UTF8Encoding(false));

            using var pemPub = RSA.Create();
            pemPub.ImportParameters(signer.ExportParameters(false));
            using var writtenDoc = JsonDocument.Parse(File.ReadAllText(outputPath, Encoding.UTF8));
            var writtenEnv = writtenDoc.RootElement;
            var writtenManifest = Convert.FromBase64String(writtenEnv.GetProperty("manifest").GetString()!);
            var writtenSig = Convert.FromBase64String(writtenEnv.GetProperty("signature").GetString()!);
            if (!pemPub.VerifyData(writtenManifest, writtenSig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new CryptographicException("PEM-derived public key verification failed.");
            var (_, _, verifiedJson) = VerifyChannelFile(outputPath, publicKeyJson);

            var fileBytes = File.ReadAllBytes(outputPath);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                channelPath = outputPath,
                bytes = fileBytes.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(fileBytes)),
                apkSha256,
                apkSize,
                dualRsaVerified = true,
                manifest = JsonDocument.Parse(verifiedJson).RootElement
            }, compactJson));
            return 0;
        }

        case "verify-channel":
        {
            if (args.Length != 3) throw new ArgumentException("verify-channel requires <channelJson> <publicKeyJson>");
            var (_, _, manifestJson) = VerifyChannelFile(args[1], args[2]);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                verified = true,
                channelPath = Path.GetFullPath(args[1]),
                manifest = JsonDocument.Parse(manifestJson).RootElement
            }, compactJson));
            return 0;
        }

        default:
            throw new ArgumentException("Unknown command: " + args[0]);
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
