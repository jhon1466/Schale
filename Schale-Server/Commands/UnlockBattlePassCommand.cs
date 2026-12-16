using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.Services.Client;
using Schale_Server.Services;

namespace Schale.Commands
{
    [CommandHandler("unlockbattlepass", "Command to unlock Battle Pass paid track (keep level)", "!unlockbattlepass")]
    internal class UnlockBattlePassCommand : Command
    {
        public UnlockBattlePassCommand(IClientConnection connection, string[] args, bool validate = true) : base(connection, args, validate) { }

        public override async Task Execute()
        {
            using var context = await connection.Context.CreateDbContextAsync();
            var account = context.GetAccount(connection.AccountServerId);

            var battlePassExcel = connection.ExcelTableService.GetTable<BattlePassInfoExcelT>();
            var battlePassService = new BattlePassService(connection.ExcelTableService);
            var now = account.GameSettings.ServerDateTime();

            foreach (var season in battlePassExcel)
            {
                await battlePassService.UnlockSeasonAsync(
                    context, account.ServerId, season, setMaxLevel: false, now);
            }

            await DailyRecordAttendanceService.UnlockAllSpecialPassesAsync(context, account);
            await context.SaveChangesAsync();
            await connection.SendChatMessage("Unlocked Battle Pass Paid Track & Work Support Special Pass!");
        }
    }
}
