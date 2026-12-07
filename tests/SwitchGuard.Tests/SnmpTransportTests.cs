using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SwitchGuard.Infrastructure;
using Xunit;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Tests;

public sealed class SnmpTransportTests {
    private const string Root="1.3.6.1.2.1.2.2.1.7";
    [Fact] public async Task GetAndSetUseBoundInterfaceAndValidateResponseRequestId() {
        using var agent=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        var port=((IPEndPoint)agent.Client.LocalEndPoint!).Port;
        var nic=NetworkInterface.GetAllNetworkInterfaces().Single(n=>n.NetworkInterfaceType==NetworkInterfaceType.Loopback);
        var client=new SnmpClient(IPAddress.Loopback,IPAddress.Loopback,"test-only",nic.GetIPProperties().GetIPv4Properties()!.Index,port);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server=Task.Run(async()=>{
            for(int i=0;i<2;i++) {
                var packet=await agent.ReceiveAsync(timeout.Token);
                Assert.Equal(IPAddress.Loopback,packet.RemoteEndPoint.Address);
                var request=MessageFactory.ParseMessages(packet.Buffer,new UserRegistry()).Single();
                Assert.Equal("test-only",request.Community().ToString());
                Assert.Equal(i==0?SnmpType.GetRequestPdu:SnmpType.SetRequestPdu,request.TypeCode());
                if(i==1)Assert.Equal(2,((Integer32)request.Pdu().Variables.Single().Data).ToInt32());
                var variables=new List<Variable>{new(new ObjectIdentifier(Root+".507"),new Integer32(i==0?1:2))};
                var wrong=new ResponseMessage(request.Pdu().RequestId.ToInt32()-1,VersionCode.V2,new OctetString("test-only"),ErrorCode.NoError,0,variables);
                await agent.SendAsync(wrong.ToBytes(),packet.RemoteEndPoint,timeout.Token);
                var reply=new ResponseMessage(request.Pdu().RequestId.ToInt32(),VersionCode.V2,new OctetString("test-only"),ErrorCode.NoError,0,variables);
                await agent.SendAsync(reply.ToBytes(),packet.RemoteEndPoint,timeout.Token);
            }
        },timeout.Token);
        Assert.Equal(1,((Integer32)(await client.Get([Root+".507"],timeout.Token)).Single().Data).ToInt32());
        Assert.Equal(2,((Integer32)(await client.SetAdmin(507,false,timeout.Token)).Single().Data).ToInt32());
        await server;
    }
    [Fact] public async Task WalkDoesNotLoopOnBrokenAgent() {
        using var agent=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        var client=new SnmpClient(IPAddress.Loopback,IPAddress.Loopback,"test",port:((IPEndPoint)agent.Client.LocalEndPoint!).Port);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server=Task.Run(async()=>{
            var packet=await agent.ReceiveAsync(timeout.Token);
            var request=MessageFactory.ParseMessages(packet.Buffer,new UserRegistry()).Single();
            var response=new ResponseMessage(request.Pdu().RequestId.ToInt32(),VersionCode.V2,new OctetString("test"),ErrorCode.NoError,0,[new(new ObjectIdentifier(Root),new Integer32(1))]);
            await agent.SendAsync(response.ToBytes(),packet.RemoteEndPoint,timeout.Token);
        },timeout.Token);
        await Assert.ThrowsAsync<OperationException>(()=>client.Walk(Root,timeout.Token));await server;
    }
    [Fact] public async Task WalkFinishesAtNextSubtreeWithoutIncludingIt() {
        using var agent=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        var client=new SnmpClient(IPAddress.Loopback,IPAddress.Loopback,"test",port:((IPEndPoint)agent.Client.LocalEndPoint!).Port);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server=Task.Run(async()=>{
            var packet=await agent.ReceiveAsync(timeout.Token);var request=MessageFactory.ParseMessages(packet.Buffer,new UserRegistry()).Single();
            var reply=new ResponseMessage(request.Pdu().RequestId.ToInt32(),VersionCode.V2,new OctetString("test"),ErrorCode.NoError,0,[new(new ObjectIdentifier(Root+".507"),new Integer32(1)),new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.8.507"),new Integer32(2))]);
            await agent.SendAsync(reply.ToBytes(),packet.RemoteEndPoint,timeout.Token);
        },timeout.Token);
        var result=await client.Walk(Root,timeout.Token);Assert.Single(result);Assert.Equal(Root+".507",result[0].Id.ToString());await server;
    }
    [Fact] public async Task WrongCommunityTimeoutSendsOnePacketWithoutRetryOrFallback() {
        using var agent=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        var client=new SnmpClient(IPAddress.Loopback,IPAddress.Loopback,"wrong-test-only",port:((IPEndPoint)agent.Client.LocalEndPoint!).Port);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var operation=client.Get([Root+".507"],timeout.Token);
        var packet=await agent.ReceiveAsync(timeout.Token);
        var request=MessageFactory.ParseMessages(packet.Buffer,new UserRegistry()).Single();
        Assert.Equal("wrong-test-only",request.Community().ToString());
        var error=await Assert.ThrowsAsync<OperationException>(()=>operation);
        Assert.Contains("Нет ответа SNMP",error.Message);
        Assert.Equal(0,agent.Available);
    }
}
