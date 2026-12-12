using BHS.CRG.Domain.Common;

namespace BHS.CRG.Modules.Work.Data;

internal static class NonProjectWork
{
    internal static string? Check(Guid? workTypeId, Guid? unitId, string? description, decimal? volume = null)
    {
        var text = ReportRules.Text(description);
        if (workTypeId is null)
        {
            if (text is null || unitId is not null || volume is not null)
                throw new InvalidRequestException("Опишите работу. У свободной работы нет единицы и объёма.");
            return text;
        }

        if (workTypeId == Guid.Empty || unitId is null || unitId == Guid.Empty || text is not null)
            throw new InvalidRequestException("Выберите вид работы и его единицу измерения из справочника.");
        if (volume is { } amount && (amount <= 0m || amount > ReportRules.MaxVolume
                                     || decimal.Round(amount, ReportRules.VolumeScale) != amount))
            throw new InvalidRequestException("Объём должен быть положительным и содержать до четырёх дробных знаков.");

        return null;
    }
}
