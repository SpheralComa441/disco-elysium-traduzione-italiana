using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using DE;

namespace Disco;

internal static class MacPort
{
    private static readonly string LockitPath = Path.Combine(
        "StreamingAssets", "AssetBundles", "OSX", "lockits", "spanish");

    public static int Main(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Uso: DiscoItaMac <disco.app> <archivio della traduzione> <dati temporanei> <output>");
            return 2;
        }

        try
        {
            string gameData = Path.Combine(args[0], "Contents", "Resources", "Data");
            string payloadDirectory = args[2];
            string output = args[3];
            Payload payload = ExtractPayload(args[1], payloadDirectory);
            Console.WriteLine($"Traduzione italiana {payload.Text("version").Trim()}");
            var patcher = new PatchEngine { Log = Console.WriteLine };
            byte[] lockit = patcher.PatchLockit(File.ReadAllBytes(Path.Combine(gameData, LockitPath)),
                payload, out var languageSchema);
            byte[] resources = patcher.PatchResources(File.ReadAllBytes(Path.Combine(gameData, "resources.assets")),
                payload, languageSchema);
            VerifyTexts(payload, lockit, resources, languageSchema);

            ImageBundles.Build(gameData, payloadDirectory, output);
            Directory.CreateDirectory(Path.Combine(output, Path.GetDirectoryName(LockitPath)));
            File.WriteAllBytes(Path.Combine(output, LockitPath), lockit);
            File.WriteAllBytes(Path.Combine(output, "resources.assets"), resources);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Preparazione della traduzione fallita. {error.Message}");
            return 1;
        }
    }

    private static Payload ExtractPayload(string zipPath, string destination)
    {
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(zipPath);
        var files = archive.Entries.ToLookup(entry => entry.FullName.Replace('\\', '/'), StringComparer.Ordinal);
        foreach (string name in Payload.Required.Concat(new[] { "immagini.bundle", "immagini_dislessia.bundle" }))
        {
            var candidates = files["dati/" + name].ToArray();
            if (candidates.Length != 1)
                throw new InvalidDataException($"Il file dati/{name} deve comparire una volta nell'archivio _cmd.zip.");
            candidates[0].ExtractToFile(Path.Combine(destination, name));
        }
        return Payload.LoadFolder(destination);
    }

    private static void VerifyTexts(Payload payload, byte[] lockit, byte[] resources, List<TypeNode> languageSchema)
    {
        var translated = SerializedFile.Load(Bundle.Load(lockit).FindSerialized().Data);
        foreach (Lockit group in Loc.ReadLockits(translated))
        {
            string kind = Loc.Kind(group.Name);
            if (kind is not ("General" or "Dialogues"))
                continue;
            var expected = payload.Strings(kind.ToLowerInvariant() + ".tsv");
            if (group.Terms.Any(term => expected.TryGetValue(term.Key, out string text) && term.Text != text))
                throw new InvalidDataException($"Verifica delle stringhe fallita per {kind}.");
        }

        var assets = SerializedFile.Load(resources);
        SObject FindObject(string name) => assets.Objects.Single(item =>
            assets.Types[item.TypeID].ClassID == 114 && PatchEngine.MonoName(assets, item) == name);
        var skills = SkillLabels.Parse(assets.GetData(FindObject("CharsheetSkillLabelsSpanish")));
        var expectedSkills = payload.Rows("skills.tsv").ToDictionary(row => int.Parse(row[0]), row => row[1]);
        if (skills.Items.Any(skill => expectedSkills.TryGetValue(skill.Id, out string text) && skill.Text != text))
            throw new InvalidDataException("Verifica delle etichette delle abilità fallita.");

        var reader = new BinReader(assets.GetData(FindObject("LanguagesNamesLockit")), assets.Endian != 0);
        int nodeIndex = 0;
        var names = ((OMap)TypeTreeIO.Read(languageSchema, ref nodeIndex, reader)).M("mSource");
        int spanish = names.L("mLanguages").FindIndex(item => ((OMap)item).S("Name") == "Spanish");
        foreach (string[] row in payload.Rows("langnames.tsv"))
        {
            OMap term = names.L("mTerms").Cast<OMap>().SingleOrDefault(item => item.S("Term") == row[0]);
            if (term is null && row[0] != "LANGUAGE_NAME")
                continue;
            var values = term?.L("Languages") ?? throw new InvalidDataException("Nome della lingua assente.");
            if (spanish < 0 || spanish >= values.Count || !Equals(values[spanish], row[2]))
                throw new InvalidDataException($"Verifica della voce di lingua fallita per {row[0]}.");
        }
    }
}
