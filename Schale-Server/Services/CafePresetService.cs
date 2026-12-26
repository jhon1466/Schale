using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;

namespace Schale_Server.Services;

// Saved cafe designs: the player's own ones and the ones copied from a cafe they visit.
public class CafePresetService
{
    private const int DefaultSlotCount = 10;

    private readonly ExcelTableService _excel;
    private readonly CafeManager _cafeManager;

    public CafePresetService(ExcelTableService excel, CafeManager cafeManager)
    {
        _excel = excel;
        _cafeManager = cafeManager;
    }

    private int SlotCount
    {
        get
        {
            var configured = _excel.GetTable<ConstCommonExcelT>().FirstOrDefault()?.CafePresetSlotCount ?? 0;
            return configured > 0 ? configured : DefaultSlotCount;
        }
    }

    // The client draws exactly the slots it is sent, so unused ones have to be listed too.
    public async Task<List<CafePresetDB>> List(SchaleDataContext context, AccountDBServer account, CafePresetType type)
    {
        var saved = await context.CafePresetSlots
            .Where(x => x.AccountServerId == account.ServerId && x.PresetType == type)
            .ToListAsync();

        return Enumerable.Range(0, SlotCount).Select(slot =>
        {
            var row = saved.FirstOrDefault(x => x.SlotId == slot);
            return new CafePresetDB
            {
                ServerId = row?.ServerId ?? 0,
                SlotId = slot,
                PresetName = row?.PresetName ?? string.Empty,
                IsEmpty = row == null || row.Pieces.Count == 0
            };
        }).ToList();
    }

    public async Task Save(SchaleDataContext context, AccountDBServer account, long cafeDBId, int slotId)
    {
        await EnsureOwnCafe(context, account, cafeDBId);
        await Store(context, account, CafePresetType.Preset, slotId, account.ServerId, cafeDBId);
    }

    public async Task Copy(SchaleDataContext context, AccountDBServer account, long targetAccountId, long targetCafeDBId, int slotId)
    {
        var owner = await context.Accounts.FirstOrDefaultAsync(x => x.ServerId == targetAccountId);
        if (owner == null || !await context.Cafes.AnyAsync(x => x.AccountServerId == targetAccountId && x.CafeDBId == targetCafeDBId))
            throw new WebAPIException(WebAPIErrorCode.CafeNotFound, $"Cafe {targetCafeDBId} of account {targetAccountId} does not exist");

        if (!MayCopy(account, owner))
            throw new WebAPIException(WebAPIErrorCode.CafeUpdatePresetFurnitureFail, $"Account {targetAccountId} does not allow copying its cafe");

        await Store(context, account, CafePresetType.CopyPreset, slotId, targetAccountId, targetCafeDBId);
    }

    public async Task Rename(SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId, string? name)
    {
        name = name?.Trim() ?? string.Empty;
        var limit = _excel.GetTable<ConstCommonExcelT>().FirstOrDefault()?.CafePresetEditNameLength ?? 0;
        if (limit > 0 && name.Length > limit)
            throw new WebAPIException(WebAPIErrorCode.CafeRenamePresetFail, "Preset name is too long");

        (await FindOrCreate(context, account, type, slotId)).PresetName = name;
        await context.SaveChangesAsync();
    }

    public async Task Clear(SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId)
    {
        CheckSlot(type, slotId);
        var row = await Find(context, account, type, slotId);
        if (row == null)
            return;

        context.CafePresetSlots.Remove(row);
        await context.SaveChangesAsync();
    }

    public async Task<Dictionary<long, long>> CountPieces(SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId)
    {
        CheckSlot(type, slotId);
        var row = await Find(context, account, type, slotId);
        return (row?.Pieces ?? []).GroupBy(x => x.FurnitureId).ToDictionary(x => x.Key, x => x.LongCount());
    }

    // Only furniture the account owns is placed; what is missing is left out rather than granted.
    public async Task Apply(
        SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId, long cafeDBId, bool useOtherCafeFurniture)
    {
        CheckSlot(type, slotId);
        await EnsureOwnCafe(context, account, cafeDBId);

        var preset = await Find(context, account, type, slotId);
        if (preset == null || preset.Pieces.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.CafePresetIsEmpty, $"Cafe preset {slotId} is empty");

        await using var transaction = await context.Database.BeginTransactionAsync();

        var owned = await context.GetAccountFurnitures(account.ServerId).ToListAsync();
        var current = owned.Where(x => x.ItemDeploySequence != 0 && x.CafeDBId == cafeDBId).ToList();
        context.Furnitures.RemoveRange(current);
        CafeService.AddToInventory(context, account.ServerId, current);
        await context.SaveChangesAsync();

        var stock = await context.GetAccountFurnitures(account.ServerId).Where(x => x.ItemDeploySequence == 0).ToListAsync();
        var elsewhere = useOtherCafeFurniture
            ? owned.Where(x => x.ItemDeploySequence != 0 && x.CafeDBId != cafeDBId).ToList()
            : [];

        var placed = new List<FurnitureDBServer>();
        foreach (var piece in preset.Pieces)
        {
            var stack = stock.FirstOrDefault(x => x.UniqueId == piece.FurnitureId && x.StackCount > 0);
            if (stack != null)
            {
                if (--stack.StackCount == 0)
                    context.Furnitures.Remove(stack);
            }
            else
            {
                var borrowed = elsewhere.FirstOrDefault(x => x.UniqueId == piece.FurnitureId);
                if (borrowed == null)
                    continue;

                elsewhere.Remove(borrowed);
                context.Furnitures.Remove(borrowed);
            }

            placed.Add(new FurnitureDBServer
            {
                CafeDBId = cafeDBId,
                UniqueId = piece.FurnitureId,
                Location = piece.Location,
                PositionX = piece.PositionX,
                PositionY = piece.PositionY,
                Rotation = piece.Rotation,
                StackCount = 1
            });
        }

        context.AddFurnitures(account.ServerId, [.. placed]);
        await context.SaveChangesAsync();
        placed.ForEach(x => x.ItemDeploySequence = x.ServerId);
        await context.SaveChangesAsync();

        // A cafe must never be left without floor, wallpaper or background, neither this one nor the one that lent pieces.
        var cafes = await context.GetAccountCafes(account.ServerId).ToListAsync();
        await _cafeManager.RepairFurniture(context, account, cafes);
        foreach (var cafe in cafes)
            await _cafeManager.UpdateCafeData(context, account, cafe);

        await transaction.CommitAsync();
    }

    private async Task Store(
        SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId, long sourceAccountId, long sourceCafeDBId)
    {
        var row = await FindOrCreate(context, account, type, slotId);
        var deployed = await context.Furnitures.GetCafeDeployedFurniture(sourceAccountId, sourceCafeDBId)
            .OrderBy(x => x.ItemDeploySequence).ToListAsync();

        row.Pieces = deployed.Select(x => new CafePresetPiece
        {
            FurnitureId = x.UniqueId,
            Location = x.Location,
            PositionX = x.PositionX,
            PositionY = x.PositionY,
            Rotation = x.Rotation
        }).ToList();
        await context.SaveChangesAsync();
    }

    private static bool MayCopy(AccountDBServer visitor, AccountDBServer owner)
    {
        if (visitor.ServerId == owner.ServerId)
            return true;

        return owner.ContentInfo.Option.CafeAllowCopy switch
        {
            CafeAllowCopyPreset.All => true,
            CafeAllowCopyPreset.FriendOnly or CafeAllowCopyPreset.CircleAndFriend => owner.ContentInfo.FriendIds.Contains(visitor.ServerId),
            _ => false
        };
    }

    private async Task<CafePresetSlotDBServer> FindOrCreate(SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId)
    {
        CheckSlot(type, slotId);
        var row = await Find(context, account, type, slotId);
        if (row == null)
        {
            row = new CafePresetSlotDBServer { AccountServerId = account.ServerId, PresetType = type, SlotId = slotId };
            context.CafePresetSlots.Add(row);
        }
        return row;
    }

    private static Task<CafePresetSlotDBServer?> Find(SchaleDataContext context, AccountDBServer account, CafePresetType type, int slotId) =>
        context.CafePresetSlots.FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId && x.PresetType == type && x.SlotId == slotId);

    private void CheckSlot(CafePresetType type, int slotId)
    {
        if (type is not (CafePresetType.Preset or CafePresetType.CopyPreset) || slotId < 0 || slotId >= SlotCount)
            throw new WebAPIException(WebAPIErrorCode.CafePresetNotFound, $"Cafe preset {type}/{slotId} does not exist");
    }

    private static async Task EnsureOwnCafe(SchaleDataContext context, AccountDBServer account, long cafeDBId)
    {
        if (!await context.GetAccountCafes(account.ServerId).AnyAsync(x => x.CafeDBId == cafeDBId))
            throw new WebAPIException(WebAPIErrorCode.CafeNotFound, $"Cafe {cafeDBId} does not exist");
    }
}
