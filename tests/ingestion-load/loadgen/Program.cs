// CHG-454 load generator: a plant-like message mix over MQTT QoS 1. Arguments are --name value.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

double Num(string name, double fallback)
{
    var i = Array.IndexOf(args, "--" + name);
    return i < 0 ? fallback : double.Parse(args[i + 1], CultureInfo.InvariantCulture);
}
var host = Array.IndexOf(args, "--host") is var h and >= 0 ? args[h + 1] : "mosquitto";
int port = (int)Num("port", 1883), loops = (int)Num("loops", 77), unregistered = (int)Num("unregistered", 1094);
double rate = Num("rate", 600), registeredShare = Num("registered-share", 0.2), seconds = Num("seconds", 60);
double badPerSecond = Num("bad", 0), burstEvery = Num("burst-every", 0);
int burstSize = (int)Num("burst-size", 1000);

string[] mix = { "PV", "OP", "PV", "SP", "PV", "MODE", "PV", "P" };
var clients = new List<IMqttClient>();
for (var i = 0; i < 4; i++) clients.Add(await Connect(i));

long sent = 0, registered = 0, unknown = 0, bad = 0, burst = 0, failed = 0;
var step = new int[loops];
var pending = new List<Task>();
var clock = Stopwatch.StartNew();
double share = 0, nextBurst = burstEvery;
while (clock.Elapsed.TotalSeconds < seconds)
{
    var now = clock.Elapsed.TotalSeconds;
    for (; sent < (long)(now * rate); sent++)
    {
        share += registeredShare;
        if (share >= 1 - 1e-9)
        {
            share -= 1;
            var i = (int)(registered++ % loops);
            var p = mix[step[i]++ % mix.Length];
            Send($"OT/HDPE/FCS0101/Flow/FIC{10000 + i}/PIDParams/{p}", Json($"FIC{10000 + i}", "FCS0101", p == "MODE" ? 1 : 50 + sent % 100 / 100.0));
        }
        else
        {
            // every tenth payload contradicts its topic, as at the plant; some are not JSON at all
            var i = 50000 + (int)(unknown % unregistered);
            var area = $"U{unknown % 8}00_AREA";
            Send($"OT/HDPE/{area}/Flow/FIC{i}/PIDParams/{mix[unknown % mix.Length]}",
                unknown % 50 == 0 ? "### not json \0 ###" : Json($"FIC{i}", unknown % 10 == 0 ? "OTHER" : area, 1));
            unknown++;
        }
    }
    for (; bad < (long)(now * badPerSecond); bad++)
        Send($"OT/HDPE/FCS0101/Flow/FIC{10000 + bad % loops}/PIDParams/PV", "{\"value\": broken");
    if (burstEvery > 0 && now >= nextBurst)
    {
        nextBurst += burstEvery;
        for (var i = 0; i < burstSize; i++, burst++) Send("OT/HDPE/SYS/ALERT/Alert/PIDParams/PV", "{\"alert\": true}");
    }
    pending.RemoveAll(t => t.IsCompleted);
    if (pending.Count > 20_000) await Task.WhenAny(pending);
    await Task.Delay(5);
}
await Task.WhenAll(pending);
Console.WriteLine($"{{\"seconds\": {clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}, \"registered\": {registered}, " +
                  $"\"unregistered\": {unknown + burst}, \"bad\": {bad}, \"burst\": {burst}, \"failed\": {failed}}}");

async Task<IMqttClient> Connect(int i)
{
    var c = new MqttFactory().CreateMqttClient();
    await c.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(host, port).WithClientId($"load-{i}-{Guid.NewGuid():N}").Build());
    return c;
}

string Json(string loop, string area, double value) =>
    $"{{\"value\": {value.ToString(CultureInfo.InvariantCulture)}, \"unit\": \"\", \"quality\": \"GOOD\", " +
    $"\"ts\": \"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}\", \"source\": \"opc_ua\", \"seq\": 0, \"device\": \"{loop}\", " +
    $"\"area\": \"{area}\", \"line\": \"Flow\", \"enterprise\": \"\", \"site\": \"HDPE\", \"process_unit\": \"Flow\"}}";

// One client per topic keeps each signal's order.
void Send(string topic, string body) => pending.Add(Publish(clients[(int)((uint)topic.GetHashCode() % clients.Count)], topic, body));

async Task Publish(IMqttClient client, string topic, string body)
{
    var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(Encoding.UTF8.GetBytes(body))
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build();
    while (true)
    {
        try { await client.PublishAsync(message); return; }
        catch (Exception)   // the broker was restarted on purpose: connect again and send this message once more
        {
            Interlocked.Increment(ref failed);
            await Task.Delay(500);
            try { if (!client.IsConnected) await client.ReconnectAsync(); } catch { /* the next try will tell */ }
        }
    }
}
