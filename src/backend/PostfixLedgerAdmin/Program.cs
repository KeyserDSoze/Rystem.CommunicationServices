using System.Text.Json;
using Rystem.CommunicationServices.Infrastructures.Email;

if(!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("Postfix ledger administration requires Linux.");
    return 1;
}

try
{
    // Private offline operator interface. No ambient configuration, arbitrary
    // file selection, privilege escalation, deletion, or automatic recovery.
    if(args.Length<3 || !Path.IsPathFullyQualified(args[1]))
        throw new ArgumentException("Invalid administration arguments.");
    var command=args[0];
    var directory=args[1];
    var returnPath=args[2];
    object output;
    switch(command)
    {
        case "inspect" when args.Length==3 || (args.Length==4 && args[3]=="--private-selectors"):
        {
            var inventory=PostfixGenerationLedger.Inspect(directory,returnPath);
            // Do not serialize the ledger model implicitly; allowlist fields.
            var aggregate=new
            {
                originalBindings=inventory.OriginalBindings,
                legacyBindings=inventory.LegacyBindings,
                outcomeSnapshots=inventory.OutcomeSnapshots,
                committedBytes=inventory.CommittedBytes,
                heldFiles=inventory.HeldFiles,
                temporaryFiles=inventory.TemporaryFiles,
                uncertainBytes=inventory.UncertainBytes
            };
            output=args.Length==3 ? (object)aggregate : new
            {
                summary=aggregate,
                uncertainFiles=inventory.UncertainFiles.Select(x=>new
                {
                    selector=Format(x.Publication),held=x.Held,bytes=x.Bytes
                }).ToArray()
            };
            break;
        }
        case "hold" when args.Length==4:
        {
            var selection=Parse(args[3]);
            output=new
            {
                moved=PostfixGenerationLedger.HoldIncomplete(directory,returnPath,
                    selection.Generation,selection.Kind,selection.Slot)?1:0
            };
            break;
        }
        case "hold-batch" when args.Length>=4 &&
            args.Length<=3+PostfixGenerationLedger.MaximumRecoveryBatch:
        {
            var selections=args.Skip(3).Select(Parse).ToArray();
            output=new {moved=PostfixGenerationLedger.HoldIncompleteBatch(directory,returnPath,selections)};
            break;
        }
        default: throw new ArgumentException("Invalid administration command.");
    }
    Console.WriteLine(JsonSerializer.Serialize(output));
    return 0;
}
catch(Exception)
{
    // Never echo command arguments, identities, paths, or exception details.
    Console.Error.WriteLine("Postfix ledger administration failed; review private configuration and ledger state.");
    return 1;
}

static string Format(PostfixIncompletePublication selection)
{
    var generation=selection.Generation.ToString("N");
    return selection.Kind switch
    {
        null=>generation+":binding",
        PostfixOutcomeLog.Bounce=>generation+":bounce:"+selection.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PostfixOutcomeLog.Defer=>generation+":defer:"+selection.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _=>throw new ArgumentException("Invalid publication kind.")
    };
}

static PostfixIncompletePublication Parse(string value)
{
    // Canonical grammar: <lowercase 32 hex>:binding or
    // <lowercase 32 hex>:bounce|defer:0|1|2. Never a path.
    if(value.Length is <40 or >41)
        throw new ArgumentException("Invalid publication selector.");
    var parts=value.Split(':');
    if(!Guid.TryParseExact(parts[0],"N",out var generation) ||
        generation==Guid.Empty || parts[0]!=generation.ToString("N"))
        throw new ArgumentException("Invalid publication generation.");
    PostfixIncompletePublication selection;
    if(parts.Length==2 && parts[1]=="binding")
        selection=new(generation);
    else if(parts.Length==3 && parts[2] is "0" or "1" or "2")
    {
        var kind=parts[1] switch
        {
            "bounce"=>PostfixOutcomeLog.Bounce,
            "defer"=>PostfixOutcomeLog.Defer,
            _=>throw new ArgumentException("Invalid publication kind.")
        };
        selection=new(generation,kind,parts[2][0]-'0');
    }
    else throw new ArgumentException("Invalid publication selector.");
    if(Format(selection)!=value) throw new ArgumentException("Noncanonical publication selector.");
    return selection;
}
