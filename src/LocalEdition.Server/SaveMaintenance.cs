namespace LocalEdition.Server;

public static class SaveMaintenance
{
    public static bool TryRun(string[] args,string savePath,string backupRoot)
    {
        if(!args.Any(arg=>arg is "--verify-store" or "--restore-store"))return false;
        if(args.Length!=2 || args[0] is not ("--verify-store" or "--restore-store") || string.IsNullOrWhiteSpace(args[1]))
            throw new ArgumentException("Save maintenance requires exactly --verify-store <path> or --restore-store <path>.");
        var candidate=Path.GetFullPath(args[1]);
        using var package=Path.GetExtension(candidate).Equals(".zip",StringComparison.OrdinalIgnoreCase)?SaveBackupPackage.Extract(candidate):null;
        if(package is not null)candidate=package.SavePath;
        var selected=LocalStore.Open(candidate);var snapshot=selected.ExportPersistedSnapshot();
        var sourceAuthority=File.Exists(candidate+FormationReceiptPolicy.AuthoritySuffix)?File.ReadAllBytes(candidate+FormationReceiptPolicy.AuthoritySuffix):null;
        var overview=SaveManagement.DescribeSnapshot(snapshot,selected.Read());
        if (selected.Read().FormationReceiptAudit is { } selectedAudit &&
            (selectedAudit.CrossFoundation is not null || selectedAudit.CrossHomeZone is not null))
            throw new InvalidDataException("Cross-server saves require their complete cross-set archive, not single-store verification/restore.");
        if(args[0]=="--verify-store")
        {
            Console.WriteLine($"Verified complete save and its explicit authority: schema={overview.SchemaVersion}, sha256={overview.Sha256}");return true;
        }
        var active=Path.GetFullPath(savePath);
        if(active.Equals(candidate,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Restore requires a separate explicitly selected complete backup.");
        using var lease=LocalStore.AcquireWriterLease(active);
        if (SaveCheckpointStorage.HasPointer(active))
            throw new InvalidOperationException("Do not restore over a checkpoint root. Restore the complete backup into a new directory with --restore-checkpoint-backup or --restore-cross-set.");
        var before=File.ReadAllBytes(active);
        var activeHeader=System.Text.Json.JsonSerializer.Deserialize<SaveData>(before)??throw new InvalidDataException("Restore target is null.");
        if (activeHeader.FormationReceiptAudit is { } activeAudit &&
            (activeAudit.CrossFoundation is not null || activeAudit.CrossHomeZone is not null))
            throw new InvalidDataException("A cross-server save cannot be restored independently of its shared store and home zones.");
        if(activeHeader.TicketSigningKey is not {Length:32} || FormationReceiptPolicy.Identity(activeHeader)!=FormationReceiptPolicy.Identity(selected.Read()))
            throw new InvalidDataException("The selected save/authority belongs to a different store identity.");
        var currentValid=true;
        try{_=LocalStore.Open(active);}
        catch(InvalidDataException error)
        {
            currentValid=false;
            Console.WriteLine($"Explicit restore will replace an invalid save/authority pair using the verified selected pair; original error: {error.Message}");
        }
        var beforeAuthority=File.Exists(active+FormationReceiptPolicy.AuthoritySuffix)?File.ReadAllBytes(active+FormationReceiptPolicy.AuthoritySuffix):null;
        string? restoredActivation=null;
        var restoredData=selected.Read();
        if(restoredData.PublicationState is not null)
        {
            var restoredAuthority=WorldPublicationPolicy.RotateForExplicitRestore(restoredData);
            snapshot=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(restoredData);
            sourceAuthority=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(restoredAuthority);
            _=LocalStore.ValidateSnapshot(snapshot,restoredAuthority,true);
            restoredActivation=restoredData.PublicationState!.ActivationId;
        }
        var root=Path.GetFullPath(backupRoot);
        if(!currentValid)root=Path.Combine(root,"restore-invalid-prestate");
        Directory.CreateDirectory(root);
        var retained=Path.Combine(root,$"restore-before-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.json");
        WriteNew(retained,before);
        if(beforeAuthority is not null)WriteNew(retained+FormationReceiptPolicy.AuthoritySuffix,beforeAuthority);
        var pending=active+".pending-"+Guid.NewGuid().ToString("N");
        var pendingAuthority=active+FormationReceiptPolicy.AuthoritySuffix+".pending-"+Guid.NewGuid().ToString("N");
        var saveWritten=false;
        try
        {
            WriteNew(pending,snapshot);
            if(sourceAuthority is not null)WriteNew(pendingAuthority,sourceAuthority);
            File.Replace(pending,active,null);saveWritten=true;
            if(sourceAuthority is null)File.Delete(active+FormationReceiptPolicy.AuthoritySuffix);
            else if(File.Exists(active+FormationReceiptPolicy.AuthoritySuffix))File.Replace(pendingAuthority,active+FormationReceiptPolicy.AuthoritySuffix,null);
            else File.Move(pendingAuthority,active+FormationReceiptPolicy.AuthoritySuffix,overwrite:false);
            _=LocalStore.Open(active);
        }
        catch(Exception failure) when(failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if(saveWritten)
            {
                var rollback=active+".rollback-"+Guid.NewGuid().ToString("N");
                try
                {
                    WriteNew(rollback,before);File.Replace(rollback,active,null);
                    // If the authority write failed, its original bytes remain. A later validation failure requires exact prior restoration too.
                    var currentAuthority=File.Exists(active+FormationReceiptPolicy.AuthoritySuffix)?File.ReadAllBytes(active+FormationReceiptPolicy.AuthoritySuffix):null;
                    if(!(currentAuthority??[]).SequenceEqual(beforeAuthority??[]))
                    {
                        if(beforeAuthority is null)File.Delete(active+FormationReceiptPolicy.AuthoritySuffix);
                        else
                        {
                            var keyRollback=active+FormationReceiptPolicy.AuthoritySuffix+".rollback-"+Guid.NewGuid().ToString("N");
                            try
                            {
                                WriteNew(keyRollback,beforeAuthority);
                                if(File.Exists(active+FormationReceiptPolicy.AuthoritySuffix))File.Replace(keyRollback,active+FormationReceiptPolicy.AuthoritySuffix,null);
                                else File.Move(keyRollback,active+FormationReceiptPolicy.AuthoritySuffix,overwrite:false);
                            }
                            finally{if(File.Exists(keyRollback))File.Delete(keyRollback);}
                        }
                    }
                    if(currentValid)_=LocalStore.Open(active);
                }
                catch(Exception rollbackFailure) when(rollbackFailure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    throw new AggregateException($"Save/authority restore and rollback failed; complete pre-state remains at {retained}.",failure,rollbackFailure);
                }
                finally{if(File.Exists(rollback))File.Delete(rollback);}
            }
            throw new IOException($"Save/authority restore failed at {(saveWritten?"authority replacement":"snapshot replacement")}; pre-state is retained at {retained}.",failure);
        }
        finally
        {
            if(File.Exists(pending))File.Delete(pending);
            if(File.Exists(pendingAuthority))File.Delete(pendingAuthority);
        }
        Console.WriteLine(restoredActivation is null?
            $"Restored complete save and original authority; previous pair retained at {retained}. Restart the service and reopen the client.":
            $"Restored selected business state and original receipt bytes under new publication activation {restoredActivation}; selected backup unchanged, previous pair retained at {retained}. Restart the service and reopen the client.");return true;
    }
    private static void WriteNew(string path,byte[] bytes)
    {
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(bytes);file.Flush(flushToDisk:true);
    }
}
