namespace Procurement.Infrastructure.Seeding;

/// <summary>
/// One entry in the industry list the future chat UI will show in its dropdown.
/// An industry owns a list of product categories (by name). An industry with no categories
/// has no demo dataset yet and the UI should say "not yet configured".
/// </summary>
public sealed record IndustryOption(string Code, string DisplayName, IReadOnlyList<string> CategoryNames)
{
    public bool HasDemoDataset => CategoryNames.Count > 0;
}

/// <summary>
/// The intended industry options and which sample categories belong to each. This is plain data kept in code,
/// not a database table, so no schema change was needed. It is not exposed by the API yet: the industry dropdown
/// and any "industry" filter belong to the Chat Interface phase. The platform stays generic: General Procurement
/// is a first-class industry, and the rich demo datasets are only Automotive &amp; Logistics and Healthcare.
/// </summary>
public static class SampleIndustries
{
    public static IReadOnlyList<IndustryOption> All { get; } = new[]
    {
        new IndustryOption("general", "General Procurement", new[]
        {
            "Office Supplies", "IT Equipment", "Safety & PPE", "Cleaning & Facilities", "Tools & Hardware",
        }),
        new IndustryOption("automotive-logistics", "Automotive & Logistics", new[]
        {
            SampleCatalogue.VehiclePartsCategory,
            SampleCatalogue.VehicleFluidsCategory,
            SampleCatalogue.WorkshopConsumablesCategory,
            SampleCatalogue.WorkshopToolsCategory,
            SampleCatalogue.FleetSuppliesCategory,
        }),
        new IndustryOption("healthcare", "Healthcare", new[]
        {
            SampleCatalogue.MedicalConsumablesCategory,
            SampleCatalogue.MedicalPpeCategory,
            SampleCatalogue.InfectionControlCategory,
            SampleCatalogue.MedicalEquipmentCategory,
            SampleCatalogue.FacilitySuppliesCategory,
        }),

        // Intended options without a demo dataset yet.
        new IndustryOption("manufacturing", "Manufacturing", Array.Empty<string>()),
        new IndustryOption("construction", "Construction", Array.Empty<string>()),
        new IndustryOption("hospitality", "Hospitality", Array.Empty<string>()),
        new IndustryOption("it-corporate", "IT & Corporate", Array.Empty<string>()),
    };
}
