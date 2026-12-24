using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal static class PhotoUnits
{
    internal static void AddUnits(ComboBox combo) => combo.Items.AddRange(["Metres (m)", "US survey feet (ftUS)", "International feet (ft)"]);

    internal static string UnitLabel(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "m",
        LinearUnit.InternationalFoot => "ft",
        _ => "ftUS"
    };

}