using Kaitai;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using UnityEngine;
using System.Net.Http;
using PupilLabs.Serializable;

namespace PupilLabs
{
    public class DnsDiscovery : Disposable
    {
        private Socket socket;
        private byte[] buffer = new byte[1024];
        private HttpClient httpClient = null;

        public DnsDiscovery(IPAddress ip, int port)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Blocking = false;
            socket.Bind(new IPEndPoint(ip, port));
        }

        public void Abort()
        {
            //cancellation with sockets is bit problematic
            //some methods are not cancellable some return exceptions based on .NET version...
            //curently it is easiest to just close the socket and catch ObjectDisposedException
            socket.Close();
        }

        public async Task<string> DiscoverOneDevice(string name = "", int tryCount = 3)
        {
            Dictionary<string, string> devices = await DiscoverDevices(name, tryCount, 1);
            return devices.FirstOrDefault().Value;
        }

        public async Task<Dictionary<string, string>> DiscoverDevices(string name = "", int tryCount = 3, int limit = 0)
        {
            Dictionary<string, string> devices = new Dictionary<string, string>();

            for (int i = 0; i < tryCount; i++)
            {
                try
                {
                    await SendDiscoveryQuery();
                }
                catch (SocketException ex)
                {
                    Debug.Log($"[DnsDiscovery] broadcast message failed: {ex.Message}");
                    break;
                }
                Debug.Log($"[DnsDiscovery] waiting for responses {i + 1}/{tryCount}");

                int delay = 100;
                int sum = 0;
                int maxDelay = 1000;
                while (true) //handle responses from multiple devices
                {
                    socket.Receive(buffer, SocketFlags.None, out var err);
                    if (err != SocketError.Success)
                    {
                        await Task.Delay(delay);
                        sum += delay;

                        if (sum > maxDelay)
                        {
                            Debug.Log("[DnsDiscovery] no device responded in time");
                            break;
                        }
                        continue;
                    }
                    DnsPacket packet = new DnsPacket(new KaitaiStream(buffer));
                    IPAddress ip = null;
                    string deviceLabel = null;
                    foreach (var a in packet.Answers)
                    {
                        if (a.Type == DnsPacket.TypeType.A)
                        {
                            ip = new IPAddress(a.M_RawPayload);
                            Debug.Log($"[DnsDiscovery] received response from: {ip}");
                        }
                        else if (a.Type == DnsPacket.TypeType.Txt)
                        {
                            var txt = String.Join("", a.Name.Name.Select(x => x.Name));
                            Debug.Log($"[DnsDiscovery] received response from: {txt}");
                            const string namePrefix = "PI monitor:";
                            if (txt.StartsWith(namePrefix))
                            {
                                deviceLabel = txt.Substring(namePrefix.Length);
                            }
                        }
                    }
                    if (ip != null)
                    {
                        if (deviceLabel == null)
                        {
                            deviceLabel = await RestProbe(ip);
                        }
                        if (deviceLabel != null)
                        {
                            if (String.IsNullOrEmpty(name) || deviceLabel.StartsWith($"{name}:"))
                            {
                                devices[deviceLabel] = ip.ToString();
                                Debug.Log($"[DnsDiscovery] Device: {deviceLabel} with ip: {ip} added to the device dictionary");
                                if (devices.Count == limit)
                                {
                                    Debug.Log($"[DnsDiscovery] Device limit reached: {limit}");
                                    return devices;
                                }
                            }
                        }
                    }
                }
            }

            // Try localhost too
            Debug.Log("[DnsDiscovery] probing localhost");
            IPAddress localhost = IPAddress.Loopback;
            string localhostLabel = await RestProbe(localhost);
            if (localhostLabel != null && (String.IsNullOrEmpty(name) || localhostLabel.StartsWith($"{name}:")))
            {
                devices[localhostLabel] = localhost.ToString();
                Debug.Log($"[DnsDiscovery] Localhost device: {localhostLabel} added");
            }

            Debug.Log($"[DnsDiscovery] Found {devices.Count} devices");
            return devices;
        }

        protected virtual async Task SendDiscoveryQuery()
        {
            Debug.Log("[DnsDiscovery] sending broadcast message");
            IPEndPoint endpoint = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
            List<byte> bytes = new List<byte>();

            //header
            bytes.AddRange(new byte[] { 0x0, 0x0 });  // transaction id (ignored)
            bytes.AddRange(new byte[] { 0x1, 0x0 });  // standard query
            bytes.AddRange(new byte[] { 0x0, 0x1 });  // questions
            bytes.AddRange(new byte[] { 0x0, 0x0 });  // answer RRs
            bytes.AddRange(new byte[] { 0x0, 0x0 });  // authority RRs
            bytes.AddRange(new byte[] { 0x0, 0x0 });  // additional RRs

            //question section
            bytes.AddRange(new byte[] { 0x05, 0x5f, 0x68, 0x74, 0x74, 0x70, 0x04, 0x5f, 0x74, 0x63, 0x70, 0x05, 0x6c, 0x6f, 0x63, 0x61, 0x6c, 0x00, 0x00, 0x0c, 0x00, 0x01 });  // _http._tcp.local: type PTR, class IN, "QM" question

            await socket.SendToAsync(bytes.ToArray(), SocketFlags.None, endpoint);
            Debug.Log("[DnsDiscovery] broadcast message sent");
        }

        protected override void DisposeManagedResources()
        {
            httpClient?.Dispose();
            socket.Close();
        }

        private async Task<string> RestProbe(IPAddress ip)
        {
            if (httpClient == null)
            {
                httpClient = new HttpClient();
                httpClient.Timeout = TimeSpan.FromMilliseconds(1000);
            }

            try
            {
                string result = await httpClient.GetStringAsync($"http://{ip}:8080/api/status");
                Status status = new Status();
                JsonUtility.FromJsonOverwrite(result, status);
                if (status.message == "Success" && status.result != null)
                {
                    Debug.Log("[DnsDiscovery] REST probe success");
                    StatusResultItem item = status.result.FirstOrDefault(x => x.model == "Phone");
                    if (item != null)
                    {
                        string label = $"{item.data.device_name}:{item.data.device_id}";
                        Debug.Log($"[DnsDiscovery] REST probe response from: {label}");
                        return label;
                    }
                }
            }
            catch (TaskCanceledException e)
            {
                Debug.Log($"[DnsDiscovery] REST probe timed out: {e.Message}");
                return null;
            }
            catch (HttpRequestException e)
            {
                Debug.Log($"[DnsDiscovery] REST probe failed: {e.Message}");
                return null;
            }
            return null;
        }
    }
}