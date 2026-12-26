using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DE;

namespace Disco;

internal static class ImageBundles
{
    private const int AssetBundleClass = 142;
    private const int TextureClass = 28;

    public static void Build(string nativeData, string payload, string output)
    {
        string parent = Path.Combine("StreamingAssets", "AssetBundles", "OSX");
        foreach (var (group, filename) in new[]
        {
            ("images", "immagini.bundle"),
            ("images_dyslexic", "immagini_dislessia.bundle")
        })
        {
            string relative = Path.Combine(parent, group, "spanish");
            byte[] merged = Merge(Path.Combine(nativeData, relative), Path.Combine(payload, filename));
            string destination = Path.Combine(output, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllBytes(destination, merged);
        }
    }

    private static byte[] Merge(string macPath, string italianPath)
    {
        var bundle = Bundle.Load(macPath);
        var translated = Bundle.Load(italianPath);
        BundleNode macNode = bundle.FindSerialized();
        BundleNode italianNode = translated.FindSerialized();
        SerializedFile mac = SerializedFile.Load(macNode.Data);
        SerializedFile italian = SerializedFile.Load(italianNode.Data);
        if (mac.Version != 22 || italian.Version != 22 || mac.Endian != italian.Endian ||
            mac.UnityVersion != italian.UnityVersion || mac.Platform != 2 || italian.Externals.Count != 0 ||
            mac.Externals.Count != 0)
            throw new InvalidDataException("Formati dei bundle grafici non compatibili.");

        SObject macRoot = mac.Objects.Single(item => ClassOf(mac, item) == AssetBundleClass);
        SObject italianRoot = italian.Objects.Single(item => ClassOf(italian, item) == AssetBundleClass);
        var macIndex = (OMap)mac.Read(macRoot);
        var italianIndex = (OMap)italian.Read(italianRoot);
        if (macIndex.S("m_AssetBundleName") != italianIndex.S("m_AssetBundleName"))
            throw new InvalidDataException("Nome dei bundle grafici non corrispondente.");

        var macStream = bundle.FindNode(macNode.Path + ".resS") ??
            throw new InvalidDataException("Dati delle texture mancanti nel bundle Mac.");
        var italianStream = translated.FindNode(italianNode.Path + ".resS") ??
            throw new InvalidDataException("Dati delle texture mancanti nel bundle italiano.");
        int streamOffset = (macStream.Data.Length + 15) & ~15;
        byte[] stream = new byte[streamOffset + italianStream.Data.Length];
        macStream.Data.CopyTo(stream, 0);
        italianStream.Data.CopyTo(stream, streamOffset);
        macStream.Data = stream;

        var reserved = mac.Objects.Select(item => item.PathID).ToHashSet();
        var ids = new Dictionary<long, long> { [italianRoot.PathID] = macRoot.PathID };
        var items = italian.Objects.Where(item => item != italianRoot).ToArray();
        long next = 1;
        foreach (SObject item in items)
        {
            while (reserved.Contains(next))
                next++;
            ids.Add(item.PathID, next++);
        }

        int originalTypeCount = mac.Types.Count;
        var typeRecords = Enumerable.Range(0, originalTypeCount).Select(id => (File: mac, Id: id)).ToList();
        var addedTypes = new List<int>();
        var typeIds = new Dictionary<int, int>();
        foreach (int typeId in items.Select(item => item.TypeID).Distinct())
        {
            if (italian.Types[typeId].TypeDeps is { Length: > 0 })
                throw new InvalidDataException("Dipendenze dei tipi grafici inattese.");

            int targetType = typeRecords.FindIndex(record =>
                TypeRecord(italian, typeId).SequenceEqual(TypeRecord(record.File, record.Id)));
            if (targetType < 0)
            {
                targetType = typeRecords.Count;
                typeRecords.Add((italian, typeId));
                addedTypes.Add(typeId);
                mac.Types.Add(italian.Types[typeId]);
            }
            typeIds.Add(typeId, targetType);
        }

        // Il bundle per dislessia usa una cartella diversa. Il nome del file e la classe identificano
        // sprite e texture corrispondenti se la coppia è univoca.
        bool dyslexic = macIndex.S("m_AssetBundleName") == "images_dyslexic/spanish";
        var translatedEntries = italianIndex.L("m_Container").Cast<OMap>()
            .GroupBy(entry => AssetKey(italian, entry, dyslexic))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        List<object> macPreloads = macIndex.L("m_PreloadTable");
        int preloadOffset = macPreloads.Count;
        var italianPreloads = italianIndex.L("m_PreloadTable");
        RemapPointers(italianPreloads, ids);
        macPreloads.AddRange(italianPreloads);
        foreach (OMap entry in translatedEntries.Values)
        {
            var entryInfo = entry.M("second");
            if ((int)entryInfo["preloadSize"] > 0)
                entryInfo["preloadIndex"] = (int)entryInfo["preloadIndex"] + preloadOffset;
            RemapPointers(entryInfo, ids);
        }
        List<object> macEntries = macIndex.L("m_Container");
        int replaced = 0;
        foreach (OMap nativeEntry in macEntries)
        {
            if (!translatedEntries.TryGetValue(AssetKey(mac, nativeEntry, dyslexic), out OMap entry))
                continue;
            nativeEntry["second"] = entry.M("second");
            replaced++;
        }
        if (replaced == 0)
            throw new InvalidDataException("Nessuna risorsa grafica corrispondente.");
        mac.Write(macRoot, macIndex);

        foreach (SObject item in items)
        {
            var data = (OMap)italian.Read(item);
            RemapPointers(data, ids);
            if (ClassOf(italian, item) == TextureClass)
            {
                OMap location = data.M("m_StreamData");
                if (location.S("path").Length != 0)
                {
                    if (Convert.ToUInt64(location["offset"]) + Convert.ToUInt64(location["size"]) >
                        (ulong)italianStream.Data.Length)
                        throw new InvalidDataException("Texture fuori dai dati del bundle grafico.");
                    location["path"] = location.S("path").Replace(italianNode.Path, macNode.Path);
                    location["offset"] = checked(Convert.ToUInt64(location["offset"]) + (ulong)streamOffset);
                }
            }
            var imported = new SObject { PathID = ids[item.PathID], TypeID = typeIds[item.TypeID] };
            mac.Write(imported, data);
            mac.Objects.Add(imported);
        }

        macNode.Data = Save(mac, italian, addedTypes, originalTypeCount);
        byte[] bytes = bundle.SavePlain();
        var check = SerializedFile.Load(Bundle.Load(bytes).FindSerialized().Data);
        var checkIndex = (OMap)check.Read(check.Find(macRoot.PathID));
        if (check.Platform != mac.Platform || check.Types.Count != typeRecords.Count ||
            typeRecords.Where((record, id) => !TypeRecord(check, id).SequenceEqual(TypeRecord(record.File, record.Id))).Any() ||
            !check.Objects.Select(item => (item.PathID, item.TypeID))
                .SequenceEqual(mac.Objects.OrderBy(item => item.PathID).Select(item => (item.PathID, item.TypeID))) ||
            !checkIndex.L("m_Container").Cast<OMap>().Select(entry => AssetKey(check, entry))
                .SequenceEqual(macEntries.Cast<OMap>().Select(entry => AssetKey(mac, entry))))
            throw new InvalidDataException("Verifica del bundle grafico generato fallita.");
        Console.WriteLine($"  {macIndex.S("m_AssetBundleName")}: {replaced} riferimenti tradotti, {macEntries.Count - replaced} riferimenti Mac conservati");
        Console.WriteLine($"    Tipi grafici: {typeIds.Count - addedTypes.Count} riusati, {addedTypes.Count} aggiunti");
        return bytes;
    }

    private static int ClassOf(SerializedFile file, SObject item) => file.Types[item.TypeID].ClassID;

    private static (string Path, int Class) AssetKey(SerializedFile file, OMap entry, bool filenameOnly = false)
    {
        var reference = entry.M("second").M("asset");
        var item = file.Find((long)reference["m_PathID"]);
        string path = entry.S("first");
        return (filenameOnly ? Path.GetFileName(path) : path, ClassOf(file, item));
    }

    private static void RemapPointers(object value, Dictionary<long, long> ids)
    {
        if (value is List<object> list)
        {
            foreach (object child in list)
                RemapPointers(child, ids);
            return;
        }
        if (value is not OMap fields)
            return;
        if (fields.Has("m_FileID") && fields.Has("m_PathID"))
        {
            long id = (long)fields["m_PathID"];
            if ((int)fields["m_FileID"] != 0 || (id != 0 && !ids.ContainsKey(id)))
                throw new InvalidDataException("Riferimento esterno nel bundle grafico.");
            if (id != 0)
                fields["m_PathID"] = ids[id];
            return;
        }
        foreach (string field in fields.Keys)
            RemapPointers(fields[field], ids);
    }

    private static ReadOnlySpan<byte> TypeRecord(SerializedFile file, int id)
    {
        int start = file.TypeRecordPositions[id];
        return file.Raw.AsSpan(start, file.TypeRecordPositions[id + 1] - start);
    }

    private static byte[] Save(SerializedFile file, SerializedFile source, List<int> addedTypes, int originalTypes)
    {
        // Ricostruisce le tabelle preservando i metadati Mac estranei agli oggetti importati.
        var meta = new BinWriter(file.Endian != 0);
        var data = new BinWriter(file.Endian != 0);
        meta.S.Write(file.Raw, 0, file.TypeTablePos);
        meta.I32(file.Types.Count);
        meta.S.Write(file.Raw, file.TypeTablePos + 4, file.TypeRecordPositions[originalTypes] - file.TypeTablePos - 4);
        foreach (int id in addedTypes)
            meta.S.Write(TypeRecord(source, id));
        meta.I32(file.Objects.Count);
        foreach (SObject item in file.Objects.OrderBy(item => item.PathID))
        {
            meta.Align(4);
            data.Align(8);
            byte[] value = file.GetData(item);
            meta.I64(item.PathID);
            meta.I64(data.Pos);
            meta.U32((uint)value.Length);
            meta.I32(item.TypeID);
            data.Bytes(value);
        }
        int oldMetaEnd = checked(file.HeaderEnd + (int)file.MetadataSize);
        meta.S.Write(file.Raw, file.ObjTableEnd, oldMetaEnd - file.ObjTableEnd);
        int metadataSize = checked((int)meta.Pos - file.HeaderEnd);
        meta.Align(16);
        long dataOffset = meta.Pos;
        data.S.WriteTo(meta.S);
        long fileSize = meta.Pos;
        meta.Big = true;
        meta.S.Position = 20;
        meta.I32(metadataSize);
        meta.I64(fileSize);
        meta.I64(dataOffset);
        return meta.ToArray();
    }
}
