using System.Buffers.Binary;
using BlueArchiveAPI.Services;
using Schale.Crypto;
using Schale.FlatData;

namespace Shittim_Server.Services;

// Implements the exact 1.96.480345 client gift favor EXP formula:
//   - MX.Data.AcademyData.PreprocessCommon (VA 0x181A9C5B0):
//       characterFavorTags = CharacterAcademyTagsExcel.FavorItemTags
//                          U CharacterAcademyTagsExcel.FavorItemUniqueTags
//                          U ConstCommonExcel.CommonFavorItemTags
//   - MX.GameLogic.Service.CafeService.CalcGiveGiftTagCoefficient (VA 0x181111550):
//       coefficient = Math.Min(characterFavorTags.Intersect(itemExcel.Tags).Count(), itemExcel.MaxGiftTags) + 1
//   - MX.GameLogic.Service.CafeService.CanGiveGiftToCharacter (VA 0x181110E80) &
//     UICafeGiveGiftPopup.SetSelectableMax (VA 0x182602830):
//       favorExpPerGift = itemExcel.StackableFunction * coefficient
//   - MX.Data.CharacterData.TryGetMaxFavorLevel (VA 0x181AC3630):
//       maxFavorLevel = CharacterTranscendenceExcel.MaxFavorLevel[starGrade - 1]
public static class FavorExpService
{
    // Verified from 1.96.480345 Resources/Dumped/Excel/constcommonexceltable.bytes (slot 108, CommonFavorItemTags):
    // [Tag.BC (108), Tag.Bc (109), Tag.ew (513)]. Used only when constcommonexceltable.bytes cannot be read.
    private static readonly Tag[] DefaultCommonFavorItemTags =
    [
        Tag.BC,
        Tag.Bc,
        Tag.ew
    ];

    private static readonly object CommonTagsLock = new();
    private static string? _cachedCommonTagsPath;
    private static DateTime _cachedCommonTagsWriteTimeUtc;
    private static IReadOnlyList<Tag>? _cachedCommonTags;

    public static HashSet<Tag> GetCharacterFavorItemTags(ExcelTableService excel, long characterUniqueId)
    {
        var tags = new HashSet<Tag>();

        var academyTagRow = excel.GetTable<CharacterAcademyTagsExcelT>()
            .FirstOrDefault(x => x.Id == characterUniqueId);
        if (academyTagRow != null)
        {
            if (academyTagRow.FavorItemTags != null)
                foreach (var t in academyTagRow.FavorItemTags)
                    tags.Add(t);
            if (academyTagRow.FavorItemUniqueTags != null)
                foreach (var t in academyTagRow.FavorItemUniqueTags)
                    tags.Add(t);
        }

        var commonTags = ResolveCommonFavorItemTags();
        foreach (var t in commonTags)
            tags.Add(t);

        return tags;
    }

    public static long CalculateGiftTagCoefficient(IReadOnlySet<Tag> characterFavorTags, ItemExcelT itemExcel)
    {
        if (itemExcel.Tags == null || itemExcel.Tags.Count == 0 || characterFavorTags.Count == 0)
            return 1L;

        var matched = new HashSet<Tag>();
        foreach (var tag in itemExcel.Tags)
        {
            if (characterFavorTags.Contains(tag))
                matched.Add(tag);
        }

        var maxGiftTags = itemExcel.MaxGiftTags > 0 ? itemExcel.MaxGiftTags : 3;
        return Math.Min(matched.Count, maxGiftTags) + 1L;
    }

    public static long CalculateSingleGiftFavorExp(ExcelTableService excel, long characterUniqueId, ItemExcelT itemExcel)
    {
        if (itemExcel.ItemCategory == ItemCategory.Favor)
        {
            var baseExp = itemExcel.StackableFunction;
            if (baseExp <= 0)
                return 0L;

            var charTags = GetCharacterFavorItemTags(excel, characterUniqueId);
            var coeff = CalculateGiftTagCoefficient(charTags, itemExcel);
            return baseExp * coeff;
        }

        if (itemExcel.UsingResultParcelType == ParcelType.FavorExp && itemExcel.UsingResultAmount > 0)
            return itemExcel.UsingResultAmount;

        return itemExcel.StackableFunction;
    }

    public static long CalculateGiftFavorExp(
        ExcelTableService excel,
        long characterUniqueId,
        IReadOnlyDictionary<long, long> consumedItemUniqueIdAndCounts)
    {
        if (consumedItemUniqueIdAndCounts == null || consumedItemUniqueIdAndCounts.Count == 0)
            return 0L;

        var itemsById = excel.GetTable<ItemExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var charTags = GetCharacterFavorItemTags(excel, characterUniqueId);
        long totalExp = 0;

        foreach (var (itemUniqueId, count) in consumedItemUniqueIdAndCounts)
        {
            if (count <= 0 || !itemsById.TryGetValue(itemUniqueId, out var itemExcel))
                continue;

            long perItemExp;
            if (itemExcel.ItemCategory == ItemCategory.Favor)
            {
                perItemExp = itemExcel.StackableFunction > 0
                    ? itemExcel.StackableFunction * CalculateGiftTagCoefficient(charTags, itemExcel)
                    : 0L;
            }
            else if (itemExcel.UsingResultParcelType == ParcelType.FavorExp && itemExcel.UsingResultAmount > 0)
            {
                perItemExp = itemExcel.UsingResultAmount;
            }
            else
            {
                perItemExp = itemExcel.StackableFunction;
            }

            if (perItemExp > 0)
                totalExp += perItemExp * count;
        }

        return totalExp;
    }

    public static int GetMaxFavorRankForCharacter(
        IReadOnlyList<CharacterTranscendenceExcelT>? transcendenceExcels,
        long characterUniqueId,
        int starGrade,
        int currentFavorRank,
        int tableMaxLevel)
    {
        if (transcendenceExcels == null || transcendenceExcels.Count == 0 || starGrade <= 0)
            return tableMaxLevel;

        var row = transcendenceExcels.FirstOrDefault(x => x.CharacterId == characterUniqueId);
        if (row?.MaxFavorLevel == null || row.MaxFavorLevel.Count == 0)
            return tableMaxLevel;

        var idx = Math.Clamp(starGrade - 1, 0, row.MaxFavorLevel.Count - 1);
        var starCap = row.MaxFavorLevel[idx];
        if (starCap <= 0)
            return tableMaxLevel;

        // Never downgrade a student whose FavorRank was raised above StarGrade cap via GM/Trainer.
        return Math.Min(tableMaxLevel, Math.Max(currentFavorRank, starCap));
    }

    public static IReadOnlyList<Tag> ResolveCommonFavorItemTags()
    {
        var bytesPath = Path.Join(ExcelTableService.DumpedDir, "Excel", "constcommonexceltable.bytes");
        if (!File.Exists(bytesPath))
            return DefaultCommonFavorItemTags;

        var writeTimeUtc = File.GetLastWriteTimeUtc(bytesPath);
        lock (CommonTagsLock)
        {
            if (_cachedCommonTags != null &&
                string.Equals(_cachedCommonTagsPath, bytesPath, StringComparison.OrdinalIgnoreCase) &&
                _cachedCommonTagsWriteTimeUtc == writeTimeUtc)
            {
                return _cachedCommonTags;
            }
        }

        // ConstCommonExcel has schema drift in 1.96 (221 slots vs 209 compiled), so full-table FlatBuffer UnPack fails.
        // Read CommonFavorItemTags directly using the client's metadata slot index instead.
        var parsed = TryReadCommonFavorItemTagsFromBytes(bytesPath) ?? DefaultCommonFavorItemTags;
        lock (CommonTagsLock)
        {
            _cachedCommonTagsPath = bytesPath;
            _cachedCommonTagsWriteTimeUtc = writeTimeUtc;
            _cachedCommonTags = parsed;
        }
        return parsed;
    }

    internal static IReadOnlyList<Tag>? TryReadCommonFavorItemTagsFromBytes(string bytesPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(bytesPath);
            if (bytes.Length < 16)
                return null;

            TableEncryptionService.XOR("ConstCommonExcelTable", bytes);
            var span = bytes.AsSpan();

            // Root table (ConstCommonExcelTable) -> slot 0 (DataList vector of ConstCommonExcel tables).
            var rootTablePos = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(0, 4));
            if (!TryGetFieldPos(span, rootTablePos, slotIndex: 0, out var dataListFieldPos))
                return null;

            var dataListVecPos = dataListFieldPos + BinaryPrimitives.ReadInt32LittleEndian(span.Slice(dataListFieldPos, 4));
            if (dataListVecPos < 0 || dataListVecPos + 8 > span.Length)
                return null;

            var rowCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(dataListVecPos, 4));
            if (rowCount <= 0)
                return null;

            var firstElemPos = dataListVecPos + 4;
            var rowTablePos = firstElemPos + BinaryPrimitives.ReadInt32LittleEndian(span.Slice(firstElemPos, 4));

            var slotIndex = ClientExcelSchema.ClientSlotIndex("ConstCommonExcel", "CommonFavorItemTags");
            if (slotIndex < 0)
                slotIndex = 108; // Compiled schema slot (matches 1.96.480345)

            if (!TryGetFieldPos(span, rowTablePos, slotIndex, out var tagsFieldPos))
                return null;

            var tagsVecPos = tagsFieldPos + BinaryPrimitives.ReadInt32LittleEndian(span.Slice(tagsFieldPos, 4));
            if (tagsVecPos < 0 || tagsVecPos + 4 > span.Length)
                return null;

            var tagCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(tagsVecPos, 4));
            if (tagCount <= 0 || tagCount > 256 || tagsVecPos + 4 + (long)tagCount * 4 > span.Length)
                return null;

            var key = TableEncryptionService.CreateKey("ConstCommon");
            var result = new Tag[tagCount];
            for (var i = 0; i < tagCount; i++)
            {
                var raw = (Tag)BinaryPrimitives.ReadInt32LittleEndian(span.Slice(tagsVecPos + 4 + i * 4, 4));
                result[i] = TableEncryptionService.Convert(raw, key);
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetFieldPos(ReadOnlySpan<byte> buf, int tablePos, int slotIndex, out int fieldPos)
    {
        fieldPos = 0;
        if (tablePos < 0 || tablePos + 4 > buf.Length || slotIndex < 0)
            return false;

        var vtableRel = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(tablePos, 4));
        var vtablePos = tablePos - vtableRel;
        if (vtablePos < 0 || vtablePos + 4 > buf.Length)
            return false;

        var vtableLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(vtablePos, 2));
        var vtableEntryOffset = 4 + slotIndex * 2;
        if (vtableEntryOffset + 2 > vtableLen || vtablePos + vtableEntryOffset + 2 > buf.Length)
            return false;

        var fieldRel = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(vtablePos + vtableEntryOffset, 2));
        if (fieldRel == 0)
            return false;

        var pos = tablePos + fieldRel;
        if (pos < 0 || pos + 4 > buf.Length)
            return false;

        fieldPos = pos;
        return true;
    }
}
