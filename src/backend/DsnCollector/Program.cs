using System.Runtime.InteropServices;
using System.Globalization;
using Rystem.CommunicationServices.Infrastructures.Email;

if(!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("DSN delivery host requires Linux.");
    return 1;
}

using var stop=new CancellationTokenSource();
try
{
    using var interrupt=PosixSignalRegistration.Create(PosixSignal.SIGINT,context=>
    {
        context.Cancel=true;
        stop.Cancel();
    });
    using var terminate=PosixSignalRegistration.Create(PosixSignal.SIGTERM,context=>
    {
        context.Cancel=true;
        stop.Cancel();
    });
    if(args.Length>0 && args[0]=="verify-restored-state")
    {
        if(args.Length!=6 || args[5]!="--confirm-offline")
            throw new ArgumentException("Explicit offline restoration verification required.");
        var verified=RestoredCollectorVerification.Validate(args[1],args[2],args[3],args[4],offlineConfirmed:true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            verified=true,appliedReceipts=verified.AppliedReceipts,retiredReceipts=verified.RetiredReceipts,
            originalBindings=verified.OriginalBindings,outcomeSnapshots=verified.OutcomeSnapshots,
            retiredGenerations=verified.RetiredGenerations,stagedPackages=verified.StagedPackages
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="capture-archive-release")
    {
        if(args.Length!=5 || args[4]!="--confirm-archive-custody")
            throw new ArgumentException("Explicit archive custody confirmation required.");
        var removed=DsnCaptureInbox.ReleaseArchived(args[1],args[2],args[3],archiveCustodyConfirmed:true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {removed}));
        return 0;
    }
    if(args.Length>0 && args[0]=="capture-archive-copy")
    {
        if(args.Length!=4) throw new ArgumentException("Explicit staged capture required.");
        var stored=DsnCaptureInbox.ArchiveStaged(args[1],args[2],args[3]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {stored,alreadyArchived=!stored}));
        return 0;
    }
    if(args.Length>0 && args[0]=="capture-archive-verify")
    {
        if(args.Length!=3) throw new ArgumentException("Explicit capture archive required.");
        var bytes=DsnCaptureInbox.VerifyArchive(args[1],args[2]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {packages=1,bytes}));
        return 0;
    }
    if(args.Length>0 && args[0]=="inspect-inbox")
    {
        if(args.Length!=2) throw new ArgumentException("Explicit capture inbox required.");
        var inventory=DsnCaptureInbox.Inspect(args[1]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            limit=DsnCaptureInbox.MaximumPackages,ready=inventory.Ready,staged=inventory.Staged,
            temporary=inventory.Temporary,remaining=DsnCaptureInbox.MaximumPackages-inventory.Ready-inventory.Staged-inventory.Temporary,
            completeBytes=inventory.CompleteBytes,temporaryBytes=inventory.TemporaryBytes,
            hasUncertainState=inventory.Temporary!=0
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="publish-capture")
    {
        if(args.Length!=12 || args[11]!="--confirm-provenance")
            throw new ArgumentException("Explicit protected capture required.");
        var identity=ProtectedDsnCaptureInput.ParseIdentity(args[3],args[4],args[5]);
        var stored=DsnCaptureInbox.Publish(args[1],args[2],identity,ProtectedDsnCaptureInput.ParseId(args[6]),
            ProtectedDsnCaptureInput.ParseKind(args[7]),ProtectedDsnCaptureInput.ParseSlot(args[8]),args[9],
            provenanceConfirmed:args[10]=="--immutable-report");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {stored,alreadyPublished=!stored}));
        return 0;
    }
    if(args.Length>0 && args[0]=="run-inbox")
    {
        await DsnCaptureInboxHost.RunAsync(args,stop.Token);
        return 0;
    }
    if(args.Length>0 && args[0]=="stage-retained")
    {
        var result=await DsnCollectorStagingHost.StageAsync(args,stop.Token);
        if(result is not (DsnSpoolEnqueueResult.Stored or DsnSpoolEnqueueResult.Duplicate))
            throw new InvalidOperationException("Retained staging refused.");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            stored=result==DsnSpoolEnqueueResult.Stored,
            duplicate=result==DsnSpoolEnqueueResult.Duplicate
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="receipt-archive-retire")
    {
        if(args.Length!=5 || args[3]!="--confirm-archive-custody")
            throw new ArgumentException("Explicit closed receipt archive custody confirmation required.");
        var result=DsnCollectorSpool.RetireArchivedReceipt(args[1],args[2],DateTimeOffset.UtcNow,
            ParseReceiptRetention(args[4]),archiveCustodyConfirmed:true);
        if(result is not (DsnReceiptRetirementResult.Retired or DsnReceiptRetirementResult.AlreadyRetired))
            throw new InvalidOperationException("Receipt retirement refused.");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            retired=result==DsnReceiptRetirementResult.Retired,
            alreadyRetired=result==DsnReceiptRetirementResult.AlreadyRetired
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="receipt-archive-verify")
    {
        if(args.Length!=3) throw new ArgumentException("Explicit receipt archive selection required.");
        var verified=DsnCollectorSpool.VerifyReceiptArchive(args[1],args[2]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            receipts=verified.Receipts,receiptBytes=verified.ReceiptBytes,archiveBytes=verified.ArchiveBytes
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="receipt-archive-copy")
    {
        if(args.Length!=5 || args[3]!="--confirm-closed")
            throw new ArgumentException("Explicit closed receipt archive selection required.");
        var result=DsnCollectorSpool.ArchiveClosedReceipt(args[1],args[2],DateTimeOffset.UtcNow,
            ParseReceiptRetention(args[4]),closureConfirmed:true);
        if(result is not (DsnReceiptArchiveResult.Stored or DsnReceiptArchiveResult.AlreadyArchived))
            throw new InvalidOperationException("Receipt archive copy refused.");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            stored=result==DsnReceiptArchiveResult.Stored,
            alreadyArchived=result==DsnReceiptArchiveResult.AlreadyArchived
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="receipt-retention-plan")
    {
        if(args.Length<4 || args.Length>3+DsnCollectorSpool.MaximumRetentionBatch ||
            args[2]!="--confirm-closed")
            throw new ArgumentException("Explicit closed receipt selection required.");
        var candidates=args.Skip(3).Select(ParseReceiptRetention).ToArray();
        var plan=DsnCollectorSpool.AssessReceiptRetention(args[1],DateTimeOffset.UtcNow,candidates,closureConfirmed:true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            requested=plan.Requested,eligible=plan.Eligible,unknown=plan.Unknown,
            uncertain=plan.Uncertain,tooRecent=plan.TooRecent,
            eligibleLogicalBytes=plan.EligibleLogicalBytes,
            minimumRetentionDays=(int)DsnCollectorSpool.MinimumReceiptRetention.TotalDays
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="inspect-spool")
    {
        if(args.Length!=2) throw new ArgumentException("Explicit private spool required.");
        var inventory=DsnCollectorSpool.Inspect(args[1]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            outstandingLimit=DsnCollectorSpool.MaximumEntries,
            outstandingPackets=inventory.OutstandingPackets,
            outstandingRemaining=inventory.OutstandingRemaining,
            pendingPackets=inventory.PendingPackets,
            attemptedPendingPackets=inventory.AttemptedPendingPackets,
            quarantinedPackets=inventory.QuarantinedPackets,
            temporaryPackets=inventory.TemporaryPackets,
            retainedPackets=inventory.RetainedPackets,
            legacyPackets=inventory.LegacyPackets,
            packetBytes=inventory.PacketBytes,
            appliedLimit=DsnCollectorSpool.MaximumAppliedReceipts,
            appliedReceipts=inventory.AppliedReceipts,
            appliedRemaining=inventory.AppliedRemaining,
            appliedReceiptBytes=inventory.AppliedReceiptBytes,
            retiredLimit=DsnCollectorSpool.MaximumRetiredReceipts,
            retiredReceipts=inventory.RetiredReceipts,
            retiredRemaining=inventory.RetiredRemaining,
            retiredReceiptBytes=inventory.RetiredReceiptBytes,
            temporaryReceipts=inventory.TemporaryReceipts,
            temporaryReceiptBytes=inventory.TemporaryReceiptBytes,
            committedReceiptOverlaps=inventory.CommittedReceiptOverlaps,
            temporaryReceiptOverlaps=inventory.TemporaryReceiptOverlaps,
            hasUncertainState=inventory.HasUncertainState
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="recover-applied")
    {
        if(args.Length!=4 || args[3]!="--confirm-applied")
            throw new ArgumentException("Explicit applied acknowledgement confirmation required.");
        var removed=DsnCollectorSpool.RecoverApplied(args[1],args[2],acknowledgementConfirmed:true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {removed}));
        return 0;
    }
    await DsnCollectorDeliveryHost.RunAsync(args,stop.Token);
    return 0;
}
catch(OperationCanceledException) when(stop.IsCancellationRequested)
{
    return 0;
}
catch(Exception)
{
    // Do not emit exception details, arguments, file paths or sensitive data.
    Console.Error.WriteLine("DSN delivery host failed; review private configuration and spool.");
    return 1;
}

static DsnReceiptRetentionCandidate ParseReceiptRetention(string value)
{
    const string format="yyyy-MM-dd'T'HH:mm:ss'Z'";
    if(value.Length!=86 || value[65]!='@' ||
        !DateTimeOffset.TryParseExact(value[66..],format,CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var closed) ||
        closed.ToString(format,CultureInfo.InvariantCulture)!=value[66..])
        throw new ArgumentException("Invalid receipt retention candidate.");
    // The spool validates the exact retained ID, uniqueness and closure bounds.
    return new(value[..65],closed);
}
