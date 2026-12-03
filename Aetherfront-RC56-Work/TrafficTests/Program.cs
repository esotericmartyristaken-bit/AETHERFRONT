using System;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Aetherfront.Synchronization;
using Lidgren.Network;

var watch = new TransportCapacity.Stall();
long At(int seconds) => seconds * Stopwatch.Frequency;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// The caller was idle for hours before it first saw a blocked queue.
Check(!watch.Blocked(At(10_000), 8_000_000, 9000, 3), "Idle time counted as a stall");
Check(!watch.Blocked(At(10_029), 8_000_000, 8000, 3), "Acknowledged fragments ignored");
Check(!watch.Blocked(At(10_058), 8_000_000, 7999, 3), "Slow native drain ignored");
Check(!watch.Blocked(At(10_060), 7_000_000, 7999, 2), "Released backing buffer ignored");
Check(!watch.Blocked(At(10_089), 8_000_000, 8200, 3), "Timed out early after actual progress");
Check(watch.Blocked(At(10_090), 7_000_000, 7999, 2), "Refill and drain to the same watermark extended the deadline");
watch.Reset();
Check(!watch.Blocked(At(20_000), 0, 0, 0), "New blocked period inherited the prior deadline");
Check(watch.Blocked(At(20_030), 0, 0, 0), "No native backlog masked a true stall");
watch.Reset();
Check(!watch.Blocked(At(30_000), long.MaxValue, int.MaxValue, int.MaxValue), "Unavailable transport immediately failed");
Check(watch.Blocked(At(30_030), long.MaxValue, int.MaxValue, int.MaxValue), "Unavailable transport bypassed timeout");
Console.WriteLine("PASS: idle, fragment drain, released buffers, churn, no-progress timeout and reset");

var capacity = new TransportCapacity();
var peer = new NetClient(new NetPeerConfiguration("snapshot-fixture"));
var foreign = new NetClient(new NetPeerConfiguration("snapshot-fixture"));
const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
var ctor = typeof(NetConnection).GetConstructor(instance, null, new[] { typeof(NetPeer), typeof(IPEndPoint) }, null);
NetConnection Link(int port) => (NetConnection)ctor.Invoke(new object[] { peer, new IPEndPoint(IPAddress.Loopback, port) });
var busy = Link(18801);
var free = Link(18802);
var bytes = typeof(NetConnection).GetField("m_reliableOutgoingBytes", instance);
var reservations = typeof(NetConnection).GetField("m_reliableOutgoingMessages", instance);
bytes.SetValue(busy, 2097152L);
Check(capacity.HasBulkBacklog(peer, busy), "Pending multi-megabyte transfer did not defer refresh");
Check(!capacity.HasBulkBacklog(peer, free), "One connection's traffic deferred another connection");
bytes.SetValue(busy, 0L);
reservations.SetValue(busy, 2048);
Check(capacity.HasBulkBacklog(peer, busy), "Outstanding fragment reservations did not defer refresh");
reservations.SetValue(busy, 0);
Check(!capacity.HasBulkBacklog(peer, busy), "Drained connection did not resume refresh");
Check(capacity.HasBulkBacklog(foreign, busy), "A mismatched live connection was admitted");
Console.WriteLine("PASS: snapshot pressure observes per-connection bytes and fragments without starting a listener");
