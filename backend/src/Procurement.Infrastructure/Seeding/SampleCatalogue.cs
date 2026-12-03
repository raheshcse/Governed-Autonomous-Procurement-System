using Procurement.Core.Domain.Enums;

namespace Procurement.Infrastructure.Seeding;

/// <summary>
/// The demo catalogue as plain data (no database code here). Everything is fictional:
/// General Procurement (office, IT, safety, cleaning, tools) plus two richer demo industries,
/// Automotive &amp; Logistics and Healthcare. Which categories belong to which industry is listed in
/// <see cref="SampleIndustries"/>. Supplier names, brands and products are invented; any resemblance
/// to a real organisation is coincidental. There is no personal or patient information.
/// Prices are in NZ dollars, stored as integer cents (899 = NZ$8.99).
/// "reorder_level" is an optional configured attribute that lets demos show replenishment
/// (stock above, below or at zero against the reorder level) without any schema change.
/// Natural keys used to avoid duplicates: supplier Name, category Name, (category, attribute Key), product Sku.
/// </summary>
public static class SampleCatalogue
{
    // Automotive & Logistics categories ("Vehicle Parts" is the original sample category and is kept as is).
    public const string VehiclePartsCategory = "Vehicle Parts";
    public const string VehicleFluidsCategory = "Vehicle Service Fluids & Lubricants";
    public const string WorkshopConsumablesCategory = "Workshop Consumables";
    public const string WorkshopToolsCategory = "Workshop Tools & Equipment";
    public const string FleetSuppliesCategory = "Fleet & Logistics Supplies";

    // Healthcare categories.
    public const string MedicalConsumablesCategory = "Medical Consumables";
    public const string MedicalPpeCategory = "Personal Protective Equipment";
    public const string InfectionControlCategory = "Infection Control & Cleaning";
    public const string MedicalEquipmentCategory = "Medical Equipment & Accessories";
    public const string FacilitySuppliesCategory = "Healthcare Facility Supplies";

    public sealed record SupplierSeed(string Name, SupplierComplianceStatus Status);

    public sealed record CategorySeed(string Name);

    public sealed record AttributeSeed(
        string CategoryName,
        string Key,
        string Label,
        AttributeDataType DataType,
        bool IsRequired,
        string[]? AllowedValues = null);

    public sealed record ProductSeed(
        string Sku,
        string Name,
        string Description,
        string CategoryName,
        string SupplierName,
        string UnitOfMeasure,
        long UnitPriceCents,
        bool TracksStock,
        int StockQuantity,
        bool IsActive,
        string AttributesJson);

    public static IReadOnlyList<SupplierSeed> Suppliers { get; } = new[]
    {
        new SupplierSeed("Pacific Office Supplies Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Kiwi IT Distribution", SupplierComplianceStatus.Approved),
        new SupplierSeed("Southern Industrial & Safety Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Harbour Facilities Services", SupplierComplianceStatus.Approved),
        new SupplierSeed("Aotearoa Auto Parts Wholesale", SupplierComplianceStatus.Approved),
        new SupplierSeed("Budget Bulk Traders", SupplierComplianceStatus.Pending),
        new SupplierSeed("Northland Cleaning Co", SupplierComplianceStatus.Suspended),

        // Automotive & Logistics
        new SupplierSeed("Kauri Workshop Supplies Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Pohutu Lubricants Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Harakeke Fleet & Freight Supplies", SupplierComplianceStatus.Approved),
        new SupplierSeed("Rimu Brake & Drivetrain Ltd", SupplierComplianceStatus.Pending),
        new SupplierSeed("Ironbark Tool Imports Ltd", SupplierComplianceStatus.Suspended),

        // Healthcare
        new SupplierSeed("Aurelia Clinical Supplies Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Vantage Healthcare Hygiene Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Corvane Medical Equipment Ltd", SupplierComplianceStatus.Approved),
        new SupplierSeed("Starling PPE Imports Ltd", SupplierComplianceStatus.Pending),
        new SupplierSeed("Halcyon Surgical Trading Ltd", SupplierComplianceStatus.Blocked),
    };

    public static IReadOnlyList<CategorySeed> Categories { get; } = new[]
    {
        new CategorySeed("Office Supplies"),
        new CategorySeed("IT Equipment"),
        new CategorySeed("Safety & PPE"),
        new CategorySeed("Cleaning & Facilities"),
        new CategorySeed("Tools & Hardware"),
        new CategorySeed(VehiclePartsCategory),
        new CategorySeed(VehicleFluidsCategory),
        new CategorySeed(WorkshopConsumablesCategory),
        new CategorySeed(WorkshopToolsCategory),
        new CategorySeed(FleetSuppliesCategory),

        new CategorySeed(MedicalConsumablesCategory),
        new CategorySeed(MedicalPpeCategory),
        new CategorySeed(InfectionControlCategory),
        new CategorySeed(MedicalEquipmentCategory),
        new CategorySeed(FacilitySuppliesCategory),
    };

    public static IReadOnlyList<AttributeSeed> Attributes { get; } = new[]
    {
        new AttributeSeed("Office Supplies", "brand", "Brand", AttributeDataType.Text, false),
        new AttributeSeed("Office Supplies", "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed("Office Supplies", "colour", "Colour", AttributeDataType.Choice, false, new[] { "Black", "Blue", "White", "Assorted" }),

        new AttributeSeed("IT Equipment", "brand", "Brand", AttributeDataType.Text, true),
        new AttributeSeed("IT Equipment", "warranty_months", "Warranty (months)", AttributeDataType.Number, true),
        new AttributeSeed("IT Equipment", "connectivity", "Connectivity", AttributeDataType.Choice, false, new[] { "Wired", "Wireless", "Bluetooth" }),

        new AttributeSeed("Safety & PPE", "size", "Size", AttributeDataType.Choice, false, new[] { "S", "M", "L", "XL" }),
        new AttributeSeed("Safety & PPE", "standard", "Standard", AttributeDataType.Text, false),
        new AttributeSeed("Safety & PPE", "reusable", "Reusable", AttributeDataType.YesNo, true),

        new AttributeSeed("Cleaning & Facilities", "volume_litres", "Volume (litres)", AttributeDataType.Number, false),
        new AttributeSeed("Cleaning & Facilities", "hazardous", "Hazardous", AttributeDataType.YesNo, true),

        new AttributeSeed("Tools & Hardware", "material", "Material", AttributeDataType.Text, false),
        new AttributeSeed("Tools & Hardware", "power_source", "Power source", AttributeDataType.Choice, true, new[] { "Manual", "Corded", "Battery" }),

        new AttributeSeed(VehiclePartsCategory, "part_number", "Part number", AttributeDataType.Text, true),
        new AttributeSeed(VehiclePartsCategory, "vehicle_compatibility", "Vehicle compatibility", AttributeDataType.Text, false),
        new AttributeSeed(VehiclePartsCategory, "condition", "Condition", AttributeDataType.Choice, true, new[] { "New", "Reconditioned" }),
        new AttributeSeed(VehiclePartsCategory, "fitment", "Fitment position", AttributeDataType.Choice, false, new[] { "Front", "Rear", "Universal" }),
        new AttributeSeed(VehiclePartsCategory, "warranty_months", "Warranty (months)", AttributeDataType.Number, false),
        new AttributeSeed(VehiclePartsCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(VehicleFluidsCategory, "fluid_type", "Fluid type", AttributeDataType.Choice, true, new[] { "Engine oil", "Coolant", "Brake fluid", "Transmission fluid", "Screenwash", "AdBlue" }),
        new AttributeSeed(VehicleFluidsCategory, "viscosity_or_grade", "Viscosity or grade", AttributeDataType.Text, false),
        new AttributeSeed(VehicleFluidsCategory, "volume_litres", "Volume (litres)", AttributeDataType.Number, true),
        new AttributeSeed(VehicleFluidsCategory, "hazardous", "Hazardous", AttributeDataType.YesNo, true),
        new AttributeSeed(VehicleFluidsCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(WorkshopConsumablesCategory, "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed(WorkshopConsumablesCategory, "hazardous", "Hazardous", AttributeDataType.YesNo, true),
        new AttributeSeed(WorkshopConsumablesCategory, "shelf_life_months", "Shelf life (months)", AttributeDataType.Number, false),
        new AttributeSeed(WorkshopConsumablesCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(WorkshopToolsCategory, "power_source", "Power source", AttributeDataType.Choice, true, new[] { "Manual", "Corded", "Battery", "Pneumatic" }),
        new AttributeSeed(WorkshopToolsCategory, "capacity", "Capacity or range", AttributeDataType.Text, false),
        new AttributeSeed(WorkshopToolsCategory, "calibration_required", "Calibration required", AttributeDataType.YesNo, true),
        new AttributeSeed(WorkshopToolsCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(FleetSuppliesCategory, "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed(FleetSuppliesCategory, "reusable", "Reusable", AttributeDataType.YesNo, true),
        new AttributeSeed(FleetSuppliesCategory, "load_rating", "Load rating", AttributeDataType.Text, false),
        new AttributeSeed(FleetSuppliesCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(MedicalConsumablesCategory, "sterile", "Sterile", AttributeDataType.YesNo, true),
        new AttributeSeed(MedicalConsumablesCategory, "single_use", "Single use", AttributeDataType.YesNo, true),
        new AttributeSeed(MedicalConsumablesCategory, "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed(MedicalConsumablesCategory, "latex_free", "Latex free", AttributeDataType.YesNo, false),
        new AttributeSeed(MedicalConsumablesCategory, "shelf_life_months", "Shelf life (months)", AttributeDataType.Number, false),
        new AttributeSeed(MedicalConsumablesCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(MedicalPpeCategory, "ppe_type", "PPE type", AttributeDataType.Choice, true, new[] { "Mask", "Respirator", "Gown", "Gloves", "Face shield" }),
        new AttributeSeed(MedicalPpeCategory, "size", "Size", AttributeDataType.Choice, false, new[] { "S", "M", "L", "XL", "One size" }),
        new AttributeSeed(MedicalPpeCategory, "standard", "Standard", AttributeDataType.Text, false),
        new AttributeSeed(MedicalPpeCategory, "single_use", "Single use", AttributeDataType.YesNo, true),
        new AttributeSeed(MedicalPpeCategory, "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed(MedicalPpeCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(InfectionControlCategory, "active_ingredient", "Active ingredient", AttributeDataType.Text, false),
        new AttributeSeed(InfectionControlCategory, "volume_litres", "Volume (litres)", AttributeDataType.Number, false),
        new AttributeSeed(InfectionControlCategory, "hospital_grade", "Hospital grade", AttributeDataType.YesNo, true),
        new AttributeSeed(InfectionControlCategory, "hazardous", "Hazardous", AttributeDataType.YesNo, true),
        new AttributeSeed(InfectionControlCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(MedicalEquipmentCategory, "power_source", "Power source", AttributeDataType.Choice, true, new[] { "Battery", "Mains", "Manual" }),
        new AttributeSeed(MedicalEquipmentCategory, "calibration_required", "Calibration required", AttributeDataType.YesNo, true),
        new AttributeSeed(MedicalEquipmentCategory, "warranty_months", "Warranty (months)", AttributeDataType.Number, true),
        new AttributeSeed(MedicalEquipmentCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),

        new AttributeSeed(FacilitySuppliesCategory, "pack_size", "Pack size", AttributeDataType.Number, true),
        new AttributeSeed(FacilitySuppliesCategory, "single_use", "Single use", AttributeDataType.YesNo, true),
        new AttributeSeed(FacilitySuppliesCategory, "waste_stream", "Waste stream", AttributeDataType.Choice, false, new[] { "General", "Clinical", "Recycling" }),
        new AttributeSeed(FacilitySuppliesCategory, "reorder_level", "Reorder level", AttributeDataType.Number, false),
    };

    public static IReadOnlyList<ProductSeed> Products { get; } = new[]
    {
        // Office Supplies
        new ProductSeed("OFF-PAPER-A4-500", "A4 copy paper, 500 sheets", "80 gsm white A4 copy paper, one ream.", "Office Supplies", "Pacific Office Supplies Ltd", "ream", 899, true, 420, true, """{"brand":"Paperlux","pack_size":500,"colour":"White"}"""),
        new ProductSeed("OFF-PEN-BP-12", "Ballpoint pens, box of 12", "Blue medium-point ballpoint pens.", "Office Supplies", "Pacific Office Supplies Ltd", "box", 750, true, 300, true, """{"brand":"Inkwell","pack_size":12,"colour":"Blue"}"""),
        new ProductSeed("OFF-STAPLER-HD", "Heavy-duty stapler", "Desktop stapler, up to 50 sheets.", "Office Supplies", "Pacific Office Supplies Ltd", "each", 2490, true, 45, true, """{"brand":"Bindwell","pack_size":1,"colour":"Black"}"""),
        new ProductSeed("OFF-NOTE-A5-5", "A5 ruled notebooks, 5 pack", "Ruled A5 notebooks, 100 pages each.", "Office Supplies", "Pacific Office Supplies Ltd", "pack", 1650, true, 120, true, """{"brand":"Paperlux","pack_size":5,"colour":"Assorted"}"""),
        new ProductSeed("OFF-TONER-BLK", "Laser toner cartridge, black", "High-yield black toner cartridge.", "Office Supplies", "Pacific Office Supplies Ltd", "each", 12900, true, 18, true, """{"brand":"PrintWorks","pack_size":1,"colour":"Black"}"""),
        new ProductSeed("OFF-PAPER-A4-CTN", "A4 copy paper, carton of 5 reams", "Bulk carton of 80 gsm white A4 paper.", "Office Supplies", "Budget Bulk Traders", "carton", 4200, true, 50, true, """{"brand":"Paperlux","pack_size":2500,"colour":"White"}"""),

        // IT Equipment
        new ProductSeed("IT-LAPTOP-14", "Business laptop, 14-inch, 16 GB RAM", "Lightweight business laptop with 512 GB SSD.", "IT Equipment", "Kiwi IT Distribution", "each", 189900, true, 12, true, """{"brand":"Northstar","warranty_months":36,"connectivity":"Wireless"}"""),
        new ProductSeed("IT-MON-27", "27-inch monitor, 1440p", "27-inch IPS monitor with height-adjustable stand.", "IT Equipment", "Kiwi IT Distribution", "each", 52900, true, 25, true, """{"brand":"Viewpoint","warranty_months":36,"connectivity":"Wired"}"""),
        new ProductSeed("IT-KB-WL", "Wireless keyboard", "Full-size wireless keyboard.", "IT Equipment", "Kiwi IT Distribution", "each", 5990, true, 60, true, """{"brand":"Typemate","warranty_months":24,"connectivity":"Wireless"}"""),
        new ProductSeed("IT-MOUSE-BT", "Bluetooth mouse", "Compact Bluetooth mouse.", "IT Equipment", "Kiwi IT Distribution", "each", 3490, true, 80, true, """{"brand":"Typemate","warranty_months":24,"connectivity":"Bluetooth"}"""),
        new ProductSeed("IT-DOCK-USBC", "USB-C docking station", "Dual-display docking station with power delivery.", "IT Equipment", "Kiwi IT Distribution", "each", 21900, true, 15, true, """{"brand":"Northstar","warranty_months":24,"connectivity":"Wired"}"""),
        new ProductSeed("IT-HEADSET-USB", "USB headset with microphone", "Noise-reducing headset for calls.", "IT Equipment", "Kiwi IT Distribution", "each", 8990, true, 0, true, """{"brand":"ClearTalk","warranty_months":12,"connectivity":"Wired"}"""),

        // Safety & PPE
        new ProductSeed("SAF-GLOVE-NIT-L", "Nitrile gloves, box of 100 (L)", "Disposable nitrile examination gloves, size large.", "Safety & PPE", "Southern Industrial & Safety Ltd", "box", 1890, true, 200, true, """{"size":"L","standard":"EN 455","reusable":false}"""),
        new ProductSeed("SAF-HIVIS-XL", "Hi-vis vest, class 2 (XL)", "Day/night hi-vis safety vest.", "Safety & PPE", "Southern Industrial & Safety Ltd", "each", 2450, true, 75, true, """{"size":"XL","standard":"AS/NZS 4602.1","reusable":true}"""),
        new ProductSeed("SAF-BOOT-STEEL", "Safety boots, steel cap", "Steel-cap work boots.", "Safety & PPE", "Southern Industrial & Safety Ltd", "pair", 14900, true, 30, true, """{"standard":"AS/NZS 2210.3","reusable":true}"""),
        new ProductSeed("SAF-GLASSES-CLR", "Safety glasses, clear", "Scratch-resistant clear safety glasses.", "Safety & PPE", "Southern Industrial & Safety Ltd", "each", 890, true, 150, true, """{"standard":"AS/NZS 1337.1","reusable":true}"""),
        new ProductSeed("SAF-GLASSES-TINT", "Safety glasses, tinted (discontinued)", "Tinted safety glasses, no longer ordered.", "Safety & PPE", "Southern Industrial & Safety Ltd", "each", 990, true, 6, false, """{"standard":"AS/NZS 1337.1","reusable":true}"""),
        new ProductSeed("SAF-EARMUFF-C5", "Ear muffs, class 5", "Over-ear hearing protection.", "Safety & PPE", "Southern Industrial & Safety Ltd", "each", 3290, true, 40, true, """{"standard":"AS/NZS 1270","reusable":true}"""),

        // Cleaning & Facilities
        new ProductSeed("CLN-SURFACE-5L", "Multi-surface cleaner, 5 L", "General-purpose surface cleaner concentrate.", "Cleaning & Facilities", "Harbour Facilities Services", "each", 2790, true, 60, true, """{"volume_litres":5,"hazardous":false}"""),
        new ProductSeed("CLN-BLEACH-5L", "Bleach, 5 L", "Household-strength bleach.", "Cleaning & Facilities", "Harbour Facilities Services", "each", 2190, true, 35, true, """{"volume_litres":5,"hazardous":true}"""),
        new ProductSeed("CLN-TOWEL-16", "Paper hand towels, carton of 16", "Interleaved paper hand towels.", "Cleaning & Facilities", "Harbour Facilities Services", "carton", 6850, true, 55, true, """{"hazardous":false}"""),
        new ProductSeed("CLN-MOPHEAD", "Microfibre mop head", "Replacement microfibre mop head.", "Cleaning & Facilities", "Northland Cleaning Co", "each", 1290, true, 40, true, """{"hazardous":false}"""),
        new ProductSeed("SRV-WINDOW-MTH", "Window cleaning service, monthly", "Monthly external window cleaning for one site.", "Cleaning & Facilities", "Harbour Facilities Services", "service", 18500, false, 0, true, """{"hazardous":false}"""),

        // Tools & Hardware
        new ProductSeed("TOOL-DRILL-18V", "Cordless drill, 18 V", "18 V cordless drill with two batteries.", "Tools & Hardware", "Southern Industrial & Safety Ltd", "each", 17900, true, 14, true, """{"material":"Composite","power_source":"Battery"}"""),
        new ProductSeed("TOOL-SPANNER-12", "Spanner set, 12 piece", "Combination spanner set, metric.", "Tools & Hardware", "Southern Industrial & Safety Ltd", "set", 8900, true, 22, true, """{"material":"Chrome vanadium steel","power_source":"Manual"}"""),
        new ProductSeed("TOOL-LADDER-2M", "Aluminium step ladder, 2 m", "Lightweight aluminium step ladder.", "Tools & Hardware", "Southern Industrial & Safety Ltd", "each", 15900, true, 9, true, """{"material":"Aluminium","power_source":"Manual"}"""),

        // Vehicle Parts (optional sample category, kept small on purpose)
        new ProductSeed("VEH-OILFILT-STD", "Oil filter, standard fit", "Spin-on oil filter for common petrol engines.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "each", 1450, true, 140, true, """{"part_number":"OF-1450","vehicle_compatibility":"Selected 1.5 to 2.0 L petrol engines","condition":"New"}"""),
        new ProductSeed("VEH-WIPER-600", "Wiper blade, 600 mm", "Universal-fit wiper blade.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "each", 1890, true, 90, true, """{"part_number":"WB-600","condition":"New"}"""),
        new ProductSeed("VEH-BRAKEPAD-F", "Front brake pad set", "Front brake pads, ceramic compound.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "set", 7950, true, 24, true, """{"part_number":"BP-F795","vehicle_compatibility":"Selected hatchbacks and sedans","condition":"New"}"""),
        new ProductSeed("VEH-AIRFILT-CAB", "Cabin air filter, standard fit", "Pollen cabin filter for common hatchbacks and SUVs.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "each", 2150, true, 85, true, """{"part_number":"CA-2150","vehicle_compatibility":"Selected hatchbacks and SUVs","condition":"New","fitment":"Universal","warranty_months":12,"reorder_level":40}"""),
        new ProductSeed("VEH-BATT-12V60", "Car battery, 12 V 60 Ah", "Maintenance-free starter battery. Currently below its reorder level.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "each", 18900, true, 8, true, """{"part_number":"BT-6012","vehicle_compatibility":"Selected petrol and diesel passenger cars","condition":"New","fitment":"Universal","warranty_months":36,"reorder_level":10}"""),
        new ProductSeed("VEH-BRAKEDISC-F", "Front brake disc, vented (pair)", "Vented front brake discs. Out of stock; the supplier is still being onboarded.", VehiclePartsCategory, "Rimu Brake & Drivetrain Ltd", "pair", 12900, true, 0, true, """{"part_number":"BD-F129","vehicle_compatibility":"Selected hatchbacks and sedans","condition":"New","fitment":"Front","warranty_months":24,"reorder_level":6}"""),
        new ProductSeed("VEH-TYRE-19565R15", "Passenger tyre, 195/65 R15", "All-season passenger car tyre.", VehiclePartsCategory, "Aotearoa Auto Parts Wholesale", "each", 13500, true, 32, true, """{"part_number":"TY-19565","vehicle_compatibility":"Selected small and medium passenger cars","condition":"New","fitment":"Universal","warranty_months":24,"reorder_level":16}"""),

        new ProductSeed("FLU-OIL-5W30-5L", "Synthetic engine oil 5W-30, 5 L", "Fully synthetic engine oil for modern petrol engines.", VehicleFluidsCategory, "Pohutu Lubricants Ltd", "each", 6990, true, 48, true, """{"fluid_type":"Engine oil","viscosity_or_grade":"5W-30","volume_litres":5,"hazardous":false,"reorder_level":24}"""),
        new ProductSeed("FLU-COOLANT-5L", "Long-life coolant concentrate, 5 L", "Concentrated engine coolant. Below its reorder level.", VehicleFluidsCategory, "Pohutu Lubricants Ltd", "each", 3290, true, 14, true, """{"fluid_type":"Coolant","viscosity_or_grade":"Concentrate","volume_litres":5,"hazardous":true,"reorder_level":20}"""),

        new ProductSeed("WRK-BRAKECLN-500", "Brake and parts cleaner, 500 mL aerosol", "Fast-drying degreaser for brake and drivetrain parts.", WorkshopConsumablesCategory, "Kauri Workshop Supplies Ltd", "each", 1190, true, 120, true, """{"pack_size":1,"hazardous":true,"shelf_life_months":36,"reorder_level":60}"""),
        new ProductSeed("WRK-WIPES-HD90", "Heavy-duty workshop wipes, tub of 90", "Solvent-free wipes for hands and tools. Well below its reorder level.", WorkshopConsumablesCategory, "Kauri Workshop Supplies Ltd", "tub", 1490, true, 5, true, """{"pack_size":90,"hazardous":false,"reorder_level":25}"""),

        new ProductSeed("TLS-TORQUE-12", "Click torque wrench, 1/2 in drive", "Click-type torque wrench, 40 to 210 Nm.", WorkshopToolsCategory, "Kauri Workshop Supplies Ltd", "each", 14900, true, 7, true, """{"power_source":"Manual","capacity":"40 to 210 Nm","calibration_required":true,"reorder_level":3}"""),
        new ProductSeed("TLS-OBD-SCAN", "OBD-II diagnostic scanner", "Handheld fault-code reader. The supplier is currently suspended.", WorkshopToolsCategory, "Ironbark Tool Imports Ltd", "each", 17900, true, 6, true, """{"power_source":"Battery","capacity":"OBD-II passenger vehicles","calibration_required":false,"reorder_level":2}"""),

        new ProductSeed("FLT-STRAP-5M", "Ratchet load strap, 5 m", "Ratchet tie-down strap for freight and trailers.", FleetSuppliesCategory, "Harakeke Fleet & Freight Supplies", "each", 2450, true, 80, true, """{"pack_size":1,"reusable":true,"load_rating":"2000 kg","reorder_level":30}"""),
        new ProductSeed("FLT-WRAP-500", "Pallet stretch wrap, 500 mm roll", "Machine-grade stretch film for securing pallets.", FleetSuppliesCategory, "Harakeke Fleet & Freight Supplies", "roll", 2290, true, 40, true, """{"pack_size":1,"reusable":false,"reorder_level":20}"""),

        new ProductSeed("MED-GAUZE-100", "Sterile gauze swabs 10 x 10 cm, pack of 100", "Sterile, non-woven gauze swabs.", MedicalConsumablesCategory, "Aurelia Clinical Supplies Ltd", "pack", 1890, true, 180, true, """{"sterile":true,"single_use":true,"pack_size":100,"latex_free":true,"shelf_life_months":60,"reorder_level":100}"""),
        new ProductSeed("MED-SYRINGE-5ML", "Syringe 5 mL, box of 100", "Sterile single-use syringes. Below its reorder level.", MedicalConsumablesCategory, "Aurelia Clinical Supplies Ltd", "box", 3490, true, 22, true, """{"sterile":true,"single_use":true,"pack_size":100,"latex_free":true,"shelf_life_months":48,"reorder_level":40}"""),
        new ProductSeed("MED-DRESSING-100", "Adhesive wound dressings, assorted, box of 100", "Assorted-size adhesive dressings. Out of stock.", MedicalConsumablesCategory, "Aurelia Clinical Supplies Ltd", "box", 1390, true, 0, true, """{"sterile":true,"single_use":true,"pack_size":100,"latex_free":false,"shelf_life_months":36,"reorder_level":50}"""),

        new ProductSeed("PPE-MASK-50", "Surgical face masks, 3-ply, box of 50", "Type IIR fluid-resistant surgical masks.", MedicalPpeCategory, "Aurelia Clinical Supplies Ltd", "box", 1290, true, 300, true, """{"ppe_type":"Mask","size":"One size","standard":"EN 14683 Type IIR","single_use":true,"pack_size":50,"reorder_level":150}"""),
        new ProductSeed("PPE-RESP-P2-20", "Respirator mask P2, box of 20", "Fold-flat P2 respirators. Below its reorder level; the supplier is still being onboarded.", MedicalPpeCategory, "Starling PPE Imports Ltd", "box", 4890, true, 60, true, """{"ppe_type":"Respirator","size":"One size","standard":"AS/NZS 1716 P2","single_use":true,"pack_size":20,"reorder_level":80}"""),
        new ProductSeed("PPE-GLOVE-NIT-M", "Medical nitrile examination gloves, box of 100 (M)", "Powder-free nitrile examination gloves, medium.", MedicalPpeCategory, "Aurelia Clinical Supplies Ltd", "box", 1890, true, 240, true, """{"ppe_type":"Gloves","size":"M","standard":"EN 455","single_use":true,"pack_size":100,"reorder_level":120}"""),
        new ProductSeed("PPE-GOWN-L2-10", "Disposable isolation gown, pack of 10", "Level 2 fluid-resistant isolation gowns.", MedicalPpeCategory, "Aurelia Clinical Supplies Ltd", "pack", 2790, true, 45, true, """{"ppe_type":"Gown","size":"L","standard":"AAMI Level 2","single_use":true,"pack_size":10,"reorder_level":30}"""),

        new ProductSeed("INF-SANITISER-500", "Alcohol hand sanitiser gel, 500 mL", "Ethanol-based hand rub for clinical areas.", InfectionControlCategory, "Vantage Healthcare Hygiene Ltd", "each", 890, true, 140, true, """{"active_ingredient":"Ethanol 70%","volume_litres":0.5,"hospital_grade":true,"hazardous":true,"reorder_level":100}"""),
        new ProductSeed("INF-WIPES-200", "Disinfectant surface wipes, tub of 200", "Hospital-grade surface disinfectant wipes. Below its reorder level.", InfectionControlCategory, "Vantage Healthcare Hygiene Ltd", "tub", 1690, true, 36, true, """{"active_ingredient":"Quaternary ammonium compound","hospital_grade":true,"hazardous":false,"reorder_level":60}"""),

        new ProductSeed("EQP-THERM-IR", "Infrared forehead thermometer", "Non-contact digital thermometer.", MedicalEquipmentCategory, "Corvane Medical Equipment Ltd", "each", 5990, true, 12, true, """{"power_source":"Battery","calibration_required":false,"warranty_months":24,"reorder_level":6}"""),
        new ProductSeed("EQP-BPMON-ARM", "Automatic upper-arm blood pressure monitor", "Digital blood pressure monitor with memory. Below its reorder level.", MedicalEquipmentCategory, "Corvane Medical Equipment Ltd", "each", 8990, true, 3, true, """{"power_source":"Battery","calibration_required":true,"warranty_months":24,"reorder_level":5}"""),
        new ProductSeed("EQP-OXIMETER-FP", "Fingertip pulse oximeter", "Fingertip pulse oximeter. The supplier is currently blocked.", MedicalEquipmentCategory, "Halcyon Surgical Trading Ltd", "each", 4990, true, 15, true, """{"power_source":"Battery","calibration_required":false,"warranty_months":12,"reorder_level":6}"""),

        new ProductSeed("FAC-WASTEBAG-CL50", "Clinical waste bags, yellow, roll of 50", "Heavy-duty yellow clinical waste bags.", FacilitySuppliesCategory, "Vantage Healthcare Hygiene Ltd", "roll", 2490, true, 55, true, """{"pack_size":50,"single_use":true,"waste_stream":"Clinical","reorder_level":30}"""),
        new ProductSeed("FAC-BEDPAD-60", "Disposable bed protector pads, box of 60", "Absorbent disposable bed protector pads.", FacilitySuppliesCategory, "Vantage Healthcare Hygiene Ltd", "box", 3290, true, 70, true, """{"pack_size":60,"single_use":true,"waste_stream":"General","reorder_level":40}"""),
    };
}
