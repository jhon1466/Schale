using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.FlatData;

namespace BlueArchiveAPI.Services
{
    public static class AcademyService
    {
        public static Dictionary<long, List<VisitingCharacterDBServer>> CreateRandomVisitor(
            List<CharacterDBServer> characters, List<AcademyZoneExcelT> academyZoneExcels, List<long> characterIds)
        {
            var characterLookup = characters
                .GroupBy(c => c.UniqueId)
                .ToDictionary(g => g.Key, g => g.First());
            var ownedCharacterIds = characterIds.Where(characterLookup.ContainsKey).Distinct().ToList();
            var random = Random.Shared;

            return academyZoneExcels.ToDictionary(
                x => x.Id,
                x =>
                {
                    var availableCharacterIds = new List<long>(ownedCharacterIds);
                    var visitingCharacters = new List<VisitingCharacterDBServer>();
                    var studentVisitProbs = x.StudentVisitProb;
                    if (studentVisitProbs == null)
                        return visitingCharacters;

                    for (int i = 0; i < studentVisitProbs.Count; i++)
                    {
                        if (availableCharacterIds.Count == 0)
                            break;

                        var probability = studentVisitProbs[i];
                        if (random.Next(10000) < probability)
                        {
                            var randomCharacterIndex = random.Next(availableCharacterIds.Count);
                            var characterId = availableCharacterIds[randomCharacterIndex];
                            availableCharacterIds.RemoveAt(randomCharacterIndex);

                            var visitingCharacter = new VisitingCharacterDBServer
                            {
                                UniqueId = characterId,
                                ServerId = characterLookup.TryGetValue(characterId, out var existingChar)
                                    ? existingChar.ServerId
                                    : 0
                            };
                            visitingCharacters.Add(visitingCharacter);
                        }
                    }
                    return visitingCharacters;
                }
            );
        }

        public static void RefreshVisitors(
            SchaleDataContext db,
            ExcelTableService excelService,
            long accountServerId,
            AcademyDBServer academy)
        {
            var characters = db.GetAccountCharacters(accountServerId).ToList();
            var academyZones = excelService.GetTable<AcademyZoneExcelT>();
            var releaseCharIds = excelService.GetTable<CharacterExcelT>()
                .GetReleaseCharacters()
                .Select(c => c.Id)
                .ToList();

            academy.ZoneVisitCharacterDBs = CreateRandomVisitor(characters, academyZones, releaseCharIds);
        }
    }
}
