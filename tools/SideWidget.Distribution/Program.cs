using SideWidget.Infrastructure;
if(args.Length<2)throw new ArgumentException("Usage: manifest <application-directory> [full|lite] | verify <application-directory> | share <application-directory> <output-directory> | inventory <portable-zip> <output-json> | delta <portable-zip> <previous-inventory-or-zip> <output-zip>");
switch(args[0])
{
    case "manifest" when args.Length==2 || (args.Length==3 && args[2] is "full" or "lite"):
        DistributionArchive.Prepare(args[1], lite: args.Length == 3 && args[2] == "lite");
        DistributionArchive.Validate(args[1]);
        Console.WriteLine("PASS distribution manifest, dependencies and SHA-256");
        break;
    case "verify":DistributionArchive.Validate(args[1]);Console.WriteLine("PASS portable dependencies and SHA-256");break;
    case "share" when args.Length==3:Console.WriteLine(DistributionArchive.Create(args[1],args[2]));break;
    case "inventory" when args.Length==3:DistributionArchive.ExportPortableInventory(args[1],args[2]);break;
    case "delta" when args.Length==4:DistributionArchive.CreatePortableDelta(args[1],args[2],args[3]);break;
    default:throw new ArgumentException("Unknown distribution command");
}
