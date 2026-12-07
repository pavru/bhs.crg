using BHS.CRG.Domain.Common;

namespace BHS.CRG.Modules.Plan.Distribution;

internal static class AssignmentDistribution
{
    /// <summary>Доли явного рабочего объёма из долей ЛСР. Округление не создаёт и не теряет объём.</summary>
    internal static decimal[] Explicit(decimal volume, decimal? sourceVolume, decimal[] shares)
    {
        if (sourceVolume is not > 0m || shares.Sum() != sourceVolume)
            throw new ConflictException("Проверьте распределение исходной строки по разделам: доли явного объёма не определены.");

        var amounts = new decimal[shares.Length];
        decimal prefix = 0, assigned = 0;
        for (var i = 0; i < shares.Length; i++)
        {
            prefix += shares[i];
            var cumulative = decimal.Round(volume * (prefix / sourceVolume.Value), DistributionMath.Decimals,
                MidpointRounding.ToEven);
            amounts[i] = cumulative - assigned;
            assigned = cumulative;
        }
        return amounts;
    }
}
