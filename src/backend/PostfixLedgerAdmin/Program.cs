using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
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
        case "register-original" when args.Length==9 && args[8]=="--confirm-provenance":
        case "register-outcome" when args.Length==11 && args[10]=="--confirm-provenance":
        {
            var identity=ProtectedDsnCaptureInput.ParseIdentity(args[3],args[4],args[5]);
            var token=ProtectedDsnCaptureInput.ParseId(args[6]);
            var outcome=command=="register-outcome";
            var kind=outcome?ProtectedDsnCaptureInput.ParseKind(args[7]):PostfixOutcomeLog.Bounce;
            var slot=outcome?ProtectedDsnCaptureInput.ParseSlot(args[8]):0;
            var input=ProtectedDsnCaptureInput.FilePath(args[outcome?9:7]);
            ProtectedDsnCaptureInput.RequireSeparateDirectories(directory,Path.GetDirectoryName(input)!);
            var bytes=ProtectedDsnCaptureInput.Read(input,1,ProtectedDsnCaptureInput.MaximumSnapshotBytes);
            try
            {
                using var ledger=new PostfixGenerationLedger(directory,returnPath);
                var result=outcome?ledger.RegisterOutcome(identity,token,identity,kind,slot,bytes):
                    ledger.Register(identity,token,bytes);
                if(result is not (PostfixGenerationRegistration.Stored or PostfixGenerationRegistration.AlreadyRegistered))
                    throw new InvalidOperationException("Capture registration refused.");
                output=new {stored=result==PostfixGenerationRegistration.Stored,
                    alreadyRegistered=result==PostfixGenerationRegistration.AlreadyRegistered};
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            break;
        }
        case "scan-diagnostics" when args.Length==3:
        {
            // Wall-clock observation of this offline validated scan, not a latency SLA.
            var timer=System.Diagnostics.Stopwatch.StartNew();
            var inventory=PostfixGenerationLedger.Inspect(directory,returnPath);
            timer.Stop();
            output=new
            {
                originalBindings=inventory.OriginalBindings,
                outcomeSnapshots=inventory.OutcomeSnapshots,
                retiredGenerations=inventory.RetiredGenerations,
                sealedGenerations=inventory.SealedGenerations,
                reservedGenerations=inventory.ReservedGenerations,
                committedBytes=inventory.CommittedBytes,
                hasUncertainState=inventory.UncertainFiles.Count!=0,
                elapsedMilliseconds=timer.ElapsedMilliseconds
            };
            break;
        }
        case "capacity" when args.Length==3:
        {
            var inventory=PostfixGenerationLedger.Inspect(directory,returnPath);
            // These are structural slot counts, not disk free space or authorization.
            output=new
            {
                liveLimit=PostfixGenerationLedger.MaximumEntries,
                liveUsed=inventory.OriginalBindings,
                liveRemaining=PostfixGenerationLedger.MaximumEntries-inventory.OriginalBindings,
                retiredLimit=PostfixGenerationLedger.MaximumRetiredGenerations,
                retiredUsed=inventory.RetiredGenerations,
                retiredRemaining=PostfixGenerationLedger.MaximumRetiredGenerations-inventory.RetiredGenerations,
                hasUncertainState=inventory.UncertainFiles.Count!=0
            };
            break;
        }
        case "inspect" when args.Length==3 || (args.Length==4 && args[3]=="--private-selectors"):
        {
            var inventory=PostfixGenerationLedger.Inspect(directory,returnPath);
            // Do not serialize the ledger model implicitly; allowlist fields.
            var aggregate=new
            {
                originalBindings=inventory.OriginalBindings,
                legacyBindings=inventory.LegacyBindings,
                sealedGenerations=inventory.SealedGenerations,
                reservedGenerations=inventory.ReservedGenerations,
                retiredGenerations=inventory.RetiredGenerations,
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
        case "archive-verify" when args.Length==4:
        {
            if(!Guid.TryParseExact(args[3],"N",out var generation) ||
                generation==Guid.Empty || args[3]!=generation.ToString("N"))
                throw new ArgumentException("Invalid archive generation.");
            var verified=PostfixGenerationLedger.VerifyArchive(directory,returnPath,generation);
            output=new
            {
                originalBindings=verified.OriginalBindings,outcomeSnapshots=verified.OutcomeSnapshots,
                committedBytes=verified.CommittedBytes
            };
            break;
        }
        case "archive-recover-retirement" when args.Length==6 && args[5]=="--confirm-archive-custody":
        {
            var result=PostfixGenerationLedger.RecoverInterruptedRetirement(directory,returnPath,args[3],
                DateTimeOffset.UtcNow,ParseRetention(args[4]),archiveCustodyConfirmed:true);
            if(result!=PostfixArchiveRetirementResult.Retired)
                throw new InvalidOperationException("Retirement recovery refused.");
            output=new {retired=true};
            break;
        }
        case "archive-retire" when args.Length==6 && args[5]=="--confirm-archive-custody":
        {
            var result=PostfixGenerationLedger.RetireArchivedGeneration(directory,returnPath,args[3],
                DateTimeOffset.UtcNow,ParseRetention(args[4]),archiveCustodyConfirmed:true);
            if(result is not (PostfixArchiveRetirementResult.Retired or PostfixArchiveRetirementResult.AlreadyRetired))
                throw new InvalidOperationException("Archive retirement refused.");
            output=new {retired=result==PostfixArchiveRetirementResult.Retired,alreadyRetired=result==PostfixArchiveRetirementResult.AlreadyRetired};
            break;
        }
        case "archive-reserve" when args.Length==5:
        {
            var result=PostfixGenerationLedger.ReserveArchivedIdentity(directory,returnPath,args[3],
                DateTimeOffset.UtcNow,ParseRetention(args[4]));
            if(result is PostfixArchiveReservationResult.Rejected or PostfixArchiveReservationResult.Conflict)
                throw new InvalidOperationException("Archive reservation refused.");
            output=new {stored=result==PostfixArchiveReservationResult.Stored,alreadyReserved=result==PostfixArchiveReservationResult.AlreadyReserved};
            break;
        }
        case "archive-seal" when args.Length==5:
        {
            var result=PostfixGenerationLedger.SealArchivedGeneration(directory,returnPath,args[3],
                DateTimeOffset.UtcNow,ParseRetention(args[4]));
            if(result is PostfixArchiveSealResult.Rejected or PostfixArchiveSealResult.Conflict)
                throw new InvalidOperationException("Archive seal refused.");
            output=new {stored=result==PostfixArchiveSealResult.Stored,alreadySealed=result==PostfixArchiveSealResult.AlreadySealed};
            break;
        }
        case "archive-copy" when args.Length==5:
        {
            var result=PostfixGenerationLedger.ArchiveClosedGeneration(directory,returnPath,args[3],
                DateTimeOffset.UtcNow,ParseRetention(args[4]));
            if(result is PostfixArchiveResult.Rejected or PostfixArchiveResult.Conflict)
                throw new InvalidOperationException("Archive copy refused.");
            output=new {stored=result==PostfixArchiveResult.Stored,alreadyArchived=result==PostfixArchiveResult.AlreadyArchived};
            break;
        }
        case "retention-plan" when args.Length>=4 &&
            args.Length<=3+PostfixGenerationLedger.MaximumRecoveryBatch:
        {
            var candidates=args.Skip(3).Select(ParseRetention).ToArray();
            var plan=PostfixGenerationLedger.AssessRetention(directory,returnPath,DateTimeOffset.UtcNow,candidates);
            output=new
            {
                requested=plan.Requested,eligible=plan.Eligible,unknown=plan.Unknown,
                legacy=plan.Legacy,uncertain=plan.Uncertain,tooRecent=plan.TooRecent,
                eligibleLogicalBytes=plan.EligibleLogicalBytes,
                minimumRetentionDays=(int)PostfixGenerationLedger.MinimumRetention.TotalDays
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

static PostfixRetentionCandidate ParseRetention(string value)
{
    // Exact lower-case generation N + @ + UTC seconds. No offsets, paths or
    // user-controlled assessment clock. Closure is an operator assertion.
    const string format="yyyy-MM-dd'T'HH:mm:ss'Z'";
    if(value.Length!=53 || value[32]!='@' ||
        !Guid.TryParseExact(value[..32],"N",out var generation) || generation==Guid.Empty ||
        value[..32]!=generation.ToString("N") ||
        !DateTimeOffset.TryParseExact(value[33..],format,CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var closed) ||
        closed.ToString(format,CultureInfo.InvariantCulture)!=value[33..])
        throw new ArgumentException("Invalid retention candidate.");
    return new(generation,closed);
}
