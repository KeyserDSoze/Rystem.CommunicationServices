using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Limits;

/// <summary>Acceptance, delivery, later reports and the operator on one organization at once (015-AC-19).</summary>
[Collection("DKIM signing")]
public sealed class SendingConcurrencyTests : PostgresHostFixture
{
    [Fact]
    public async Task Everything_that_touches_an_organization_at_once_neither_deadlocks_nor_loses_an_answer()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        await lab.ExecuteAsync($"""
            UPDATE email_sending_controls SET standard=true WHERE tenant_id='{lab.TenantId}';
            UPDATE email_sending_settings SET minimum_sample=20, minimum_hard=5
            """);
        var platform = Guid.NewGuid();
        var operatorId = Guid.NewGuid();
        await lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{platform}','Platform');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version,is_bootstrap)
                VALUES ('{platform}','{operatorId}','admin','unused',false,0,true)
            """);
        var sender = lab.Service(new ScriptedTransport());
        var sent = new List<(Guid Message, string Address)>();
        for (var i = 0; i < 40; i++)
        {
            sent.Add((await lab.EnqueueAsync("before-" + i, $"b{i}@example.org"), $"b{i}@example.org"));
            Assert.Equal(DispatchCycleResult.AcceptedRecorded, await sender.RunOnceAsync(CancellationToken.None));
        }

        var cycles = new System.Collections.Concurrent.ConcurrentBag<DispatchCycleResult>();
        var running = true;
        var workers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            var service = lab.Service(new ScriptedTransport());
            while (Volatile.Read(ref running))
            {
                var result = await service.RunOnceAsync(CancellationToken.None);
                cycles.Add(result);
                if (result == DispatchCycleResult.Idle) await Task.Delay(10);
            }
        })).ToArray();
        // A few at a time: the test server has a hundred connections, shared with every other test.
        var few = new ParallelOptions { MaxDegreeOfParallelism = 5 };
        var work = new List<Task>
        {
            Parallel.ForEachAsync(Enumerable.Range(0, 40), few,
                async (i, _) => await lab.SubmitAsync("during-" + i, $"d{i}@example.org")),
            Parallel.ForEachAsync(sent, few, async (x, _) => await lab.ScalarAsync<int>(
                $"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{x.Message}','{x.Address}',2)")),
            Task.Run(async () =>
            {
                for (var i = 0; i < 15; i++)
                {
                    await lab.ScalarAsync<int>($"""
                        SELECT rystem_platform_sending_release('{platform}','{operatorId}',0,'{lab.TenantId}',
                            (SELECT version FROM email_sending_controls WHERE tenant_id='{lab.TenantId}'),'Again')
                        """);
                    await Task.Delay(20);
                }
            })
        };
        await Task.WhenAll(work);
        Volatile.Write(ref running, false);
        await Task.WhenAll(workers);

        Assert.True(await lab.ScalarAsync<long>(
            "SELECT count(*) FROM email_sending_events WHERE action='paused_automatically'") >= 1);
        Assert.DoesNotContain(DispatchCycleResult.RecoveryRequired, cycles);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox_deliveries WHERE state='handing_off'"));
    }
}
