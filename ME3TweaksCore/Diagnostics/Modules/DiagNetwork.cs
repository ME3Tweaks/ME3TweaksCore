using LegendaryExplorerCore.Packages;
using ME3TweaksCore.Diagnostics.Support;
using Octokit;
using SharpGLTF.Schema2;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ME3TweaksCore.Diagnostics.Modules
{
    /// <summary>
    /// Diagnostic module for LMP - network stuff
    /// </summary>
    internal class DiagNetwork : DiagModuleBase
    {
        private static readonly string vpsAddr = @"https://vps.me3tweaks.com/healthz";

        /// <summary>
        /// Public STUN servers to compare mappings against
        /// </summary>
        private static readonly (string Host, int Port)[] StunServers =
        {
            (@"stun.l.google.com", 19302),
            (@"stun.cloudflare.com", 3478),
            (@"stun1.l.google.com", 19302),
        };

        private const uint StunMagicCookie = 0x2112A442;
        private const ushort StunBindingRequest = 0x0001;
        private const ushort StunBindingSuccess = 0x0101;
        private const ushort StunAttrMappedAddress = 0x0001;
        private const ushort StunAttrXorMappedAddress = 0x0020;
        private const int StunTimeoutMs = 1000;
        private const int StunAttempts = 2;

        internal override void RunModule(LogUploadPackage package)
        {
            if (package.DiagnosticTarget.Game != MEGame.LMP)
            {
                // Don't run on this target
                return;
            }

            var diag = package.DiagnosticWriter;
            diag.AddDiagLine(@"Network", LogSeverity.DIAGSECTION);

            // Check default matchmaker
            using var client = new HttpClient();
            var request = new HttpRequestMessage(HttpMethod.Get, vpsAddr);

            // Check response
            try
            {
                HttpResponseMessage response = client.Send(request);
                using var reader = new StreamReader(response.Content.ReadAsStream());
                string body = reader.ReadToEnd();

                // Assert
                if (response.IsSuccessStatusCode)
                {
                    diag.AddDiagLine($@"Default matchmaker is reachable");
                }
                else
                {
                    diag.AddDiagLine($@"Default matchmaker is not reachable: {response.StatusCode}", LogSeverity.ERROR);
                }
            }
            catch (Exception ex)
            {
                diag.AddDiagLine($@"Default matchmaker is not reachable: {ex.Message}", LogSeverity.ERROR);
            }

            try
            {
                // Same socket for every server - if the NAT hands out a different external port per destination, it's symmetric
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                udp.Client.ReceiveTimeout = StunTimeoutMs;

                var mappings = new List<IPEndPoint>();
                foreach (var (host, port) in StunServers)
                {
                    IPEndPoint mapped = null;
                    try
                    {
                        mapped = QueryStunMapping(udp, host, port);
                    }
                    catch (Exception e)
                    {
                        MLog.Exception(e, $@"Error querying STUN server {host}: ");
                    }

                    if (mapped == null)
                    {
                        diag.AddDiagLine($@"STUN {host}:{port}: No response", LogSeverity.WARN);
                        continue;
                    }

                    mappings.Add(mapped);
                    // Don't log the IP - diags get uploaded
                    diag.AddDiagLine($@"STUN {host}:{port}: External port {mapped.Port}");
                }

                if (mappings.Count == 0)
                {
                    diag.AddDiagLine(@"NAT Mapping: Unable to reach any STUN servers. Outbound UDP may be blocked by a firewall or the network", LogSeverity.ERROR);
                }
                else if (mappings.Count == 1)
                {
                    diag.AddDiagLine(@"NAT Mapping: Inconclusive, only one STUN server responded", LogSeverity.WARN);
                }
                else if (mappings.Distinct().Count() == 1)
                {
                    diag.AddDiagLine(@"NAT Mapping: Endpoint-independent (cone NAT or no NAT). Peer to peer connections should work", LogSeverity.GOOD);
                }
                else
                {
                    diag.AddDiagLine(@"NAT Mapping: Endpoint-dependent (symmetric NAT). Peer to peer connections will likely fail", LogSeverity.ERROR);
                }
            }
            catch (Exception e)
            {
                MLog.Exception(e, @"Error checking NAT mapping: ");
                diag.AddDiagLine($@"NAT Mapping: Unable to determine: {e.Message}", LogSeverity.WARN);
            }
        }

        /// <summary>
        /// Sends a STUN binding request from the given socket and returns the external endpoint the server saw, or null if no response.
        /// </summary>
        private static IPEndPoint QueryStunMapping(UdpClient udp, string host, int port)
        {
            var serverIp = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            if (serverIp == null)
            {
                return null;
            }

            var server = new IPEndPoint(serverIp, port);
            var transactionId = RandomNumberGenerator.GetBytes(12);
            var request = new byte[20]; // Header only, no attributes
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0), StunBindingRequest);
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), StunMagicCookie);
            transactionId.CopyTo(request, 8);

            for (int attempt = 0; attempt < StunAttempts; attempt++)
            {
                udp.Send(request, request.Length, server);
                try
                {
                    while (true)
                    {
                        IPEndPoint remote = null;
                        var response = udp.Receive(ref remote);
                        var mapped = ParseBindingResponse(response, transactionId);
                        if (mapped != null)
                        {
                            return mapped;
                        }
                        // Late reply to an earlier request, keep waiting
                    }
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
                {
                    // ConnectionReset = ICMP unreachable on Windows. Retry.
                }
            }

            return null;
        }

        /// <summary>
        /// Pulls the IPv4 mapped address out of a STUN binding success response. Null if it's not a response to our transaction.
        /// </summary>
        private static IPEndPoint ParseBindingResponse(byte[] data, byte[] transactionId)
        {
            if (data.Length < 20)
            {
                return null;
            }

            if (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0)) != StunBindingSuccess
                || BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) != StunMagicCookie
                || !data.AsSpan(8, 12).SequenceEqual(transactionId))
            {
                return null;
            }

            var end = Math.Min(data.Length, 20 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)));
            IPEndPoint plainMapped = null;
            var pos = 20;
            while (pos + 4 <= end)
            {
                var attrType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
                var attrLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 2));
                var value = pos + 4;
                if (value + attrLen > end)
                {
                    break;
                }

                // Family 0x01 = IPv4: [reserved][family][port x2][addr x4]
                if (attrLen >= 8 && data[value + 1] == 0x01)
                {
                    var mappedPort = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(value + 2));
                    var mappedAddr = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(value + 4));
                    if (attrType == StunAttrXorMappedAddress)
                    {
                        return MakeEndpoint(mappedAddr ^ StunMagicCookie, mappedPort ^ (StunMagicCookie >> 16));
                    }

                    if (attrType == StunAttrMappedAddress)
                    {
                        // Older servers only send this one
                        plainMapped ??= MakeEndpoint(mappedAddr, mappedPort);
                    }
                }

                pos = value + ((attrLen + 3) & ~3); // Attributes are padded to 4 bytes
            }

            return plainMapped;
        }

        private static IPEndPoint MakeEndpoint(uint address, uint port)
        {
            var addrBytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(addrBytes, address);
            return new IPEndPoint(new IPAddress(addrBytes), (int)(port & 0xFFFF));
        }
    }
}
