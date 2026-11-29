#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.TechnologicalObjects;
using Siemens.Engineering.Hmi;
using Siemens.Engineering.Hmi.Screen;

namespace TiaMcpServer.Tia
{
    public class TiaManager : IDisposable
    {
        private TiaPortal _tiaPortal;
        private Project _currentProject;

        public string Connect(string version = null)
        {
            try
            {
                if (!string.IsNullOrEmpty(version))
                {
                    Program.UpdateTiaPath(version);
                }
                else if (!Program.AssembliesLoaded)
                {
                    // If no version specified and not loaded yet, try one more auto-detection
                    // in case TIA was opened after the server started.
                    // (Note: AutoDetectTiaPath is private in Program, but we can access TiaPath/CurrentVersion)
                    Console.Error.WriteLine($"Connecting using detected version: {Program.CurrentVersion}");
                }

                LogDebug($"Connecting to TIA Portal... (Version: {Program.CurrentVersion}, Path: {Program.TiaPath})");

                var processes = TiaPortal.GetProcesses();
                if (processes.Any())
                {
                    Console.Error.WriteLine("Found running TIA Portal process. Attempting to attach...");
                    Console.Error.WriteLine("NOTE: If this hangs, check TIA Portal window for a 'Grant Access' confirmation dialog.");
                    
                    _tiaPortal = processes.First().Attach();
                    string result = $"Attached to running TIA Portal {Program.CurrentVersion} (PID: {_tiaPortal.GetCurrentProcess().Id})";
                    
                    if (_tiaPortal.Projects.Any())
                    {
                        _currentProject = _tiaPortal.Projects.First();
                        result += $"\nDetected open project: {_currentProject.Name}";
                    }
                    return result;
                }
                else
                {
                    LogDebug("No running TIA Portal found. Launching new instance...");
                    _tiaPortal = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                    return $"Launched new TIA Portal {Program.CurrentVersion} instance (WithoutUserInterface)";
                }
            }
            catch (Exception ex)
            {
                string msg = $"Error connecting to TIA Portal: {ex.Message}";
                if (ex.InnerException != null) msg += $" -> {ex.InnerException.Message}";
                
                if (ex.Message.Contains("Siemens.Engineering"))
                {
                    msg += $"\n\nPossible cause: Siemens.Engineering.dll version mismatch or file not found at {Program.TiaPath}.";
                    msg += "\nPlease ensure the TIA Portal version matches the installed assemblies.";
                }
                
                return msg;
            }
        }

        private void LogDebug(string msg) { Console.Error.WriteLine($"DEBUG: {msg}"); }

        public string ListProjects(string path)
        {
            if (!Directory.Exists(path)) return "Directory not found.";

            var files = Directory.GetFiles(path, "*.ap*");
            if (files.Length == 0) return "No TIA Portal projects found in the specified directory.";

            return "Available projects:\n" + string.Join("\n", files.Select(f => $"- {Path.GetFileName(f)}"));
        }

        public string OpenProject(string path)
        {
            if (_tiaPortal == null) return "TIA Portal not connected. Call connect_tia first.";

            try
            {
                // Check if any project is currently open in TIA Portal (source of truth)
                if (_tiaPortal.Projects.Any())
                {
                    var openProject = _tiaPortal.Projects.First();
                    if (string.Equals(openProject.Path.FullName, path, StringComparison.OrdinalIgnoreCase))
                    {
                         _currentProject = openProject;
                         return $"Project already open: {_currentProject.Name}";
                    }
                    
                    return $"A project is already open: {openProject.Name}. Please use 'close_project' first.";
                }

                var projectComposition = _tiaPortal.Projects;
                _currentProject = projectComposition.Open(new FileInfo(path));
                return $"Successfully opened project: {_currentProject.Name}";
            }
            catch (Exception ex)
            {
                return $"Error opening project: {ex.Message}";
            }
        }

        public string CloseProject()
        {
            if (_tiaPortal == null) return "TIA Portal not connected.";
            
            try
            {
                if (_tiaPortal.Projects.Any())
                {
                    var project = _tiaPortal.Projects.First();
                    string name = project.Name;
                    project.Close();
                    _currentProject = null;
                    return $"Successfully closed project: {name}";
                }
                return "No project is currently open.";
            }
            catch (Exception ex)
            {
                return $"Error closing project: {ex.Message}";
            }
        }

        public string GetProjectInfo()
        {
            if (_currentProject == null) return "No project is currently open in TIA Portal.";

            var allDevices = GetAllDevices(_currentProject).ToList();
            var summary = $"Project: {_currentProject.Name}\n" +
                          $"Path: {_currentProject.Path.FullName}\n" +
                          $"Device Count: {allDevices.Count}\n\n" +
                          "Devices:\n" +
                          string.Join("\n", allDevices.Select(d => $"- {d.Name} [{GetDeviceCategory(d.TypeIdentifier)}] ({d.TypeIdentifier})"));

            return summary;
        }

        public string ListDevices()
        {
            if (_currentProject == null) return "[]"; // No project open
            
            var devicesList = new List<object>();
            try
            {
                foreach (Device device in GetAllDevices(_currentProject))
                {
                    var deviceObj = new Dictionary<string, object>
                    {
                        { "Name", device.Name },
                        { "Type", device.TypeIdentifier },
                        { "Category", GetDeviceCategory(device.TypeIdentifier) }
                    };

                    // Try to get attributes from top level device if possible (though often they are on items)
                    try { var val = device.GetAttribute("ArticleNumber"); if (val != null) deviceObj["ArticleNumber"] = val; } catch { }
                    try { var val = device.GetAttribute("Version"); if (val != null) deviceObj["Version"] = val; } catch { }

                    deviceObj["Items"] = GetDeviceItemsHierarchy(device.DeviceItems);
                    
                    devicesList.Add(deviceObj);
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Error = ex.Message });
            }
            
            return JsonConvert.SerializeObject(devicesList, Formatting.Indented);
        }

        private List<object> GetDeviceItemsHierarchy(DeviceItemComposition items)
        {
            var list = new List<object>();
            foreach (DeviceItem item in items)
            {
                var itemObj = new Dictionary<string, object>
                {
                    { "Name", item.Name },
                    { "Classification", item.Classification.ToString() }
                };

                // Helper to safely get attribute and log failures
                void AddAttribute(string jsonKey, string attrName)
                {
                    try
                    {
                        var val = item.GetAttribute(attrName);
                        if (val != null)
                        {
                            itemObj[jsonKey] = val.ToString();
                        }
                    }
                    catch (Exception ex)
                    {
                        try 
                        { 
                            File.AppendAllText("tia_attributes_debug.log", $"[{item.Name}] Failed to get '{attrName}': {ex.Message}\n"); 
                        } catch { }
                    }
                }

                AddAttribute("ArticleNumber", "ArticleNumber");
                if (!itemObj.ContainsKey("ArticleNumber"))
                {
                    AddAttribute("ArticleNumber", "OrderNumber");
                }
                
                AddAttribute("Version", "Version");
                if (!itemObj.ContainsKey("Version")) AddAttribute("Version", "Firmware");
                if (!itemObj.ContainsKey("Version")) AddAttribute("Version", "FirmwareVersion");

                AddAttribute("TypeName", "TypeName");
                AddAttribute("Position", "PositionNumber");

                // Children
                var children = GetDeviceItemsHierarchy(item.DeviceItems);
                if (children.Any())
                {
                    itemObj["Children"] = children;
                }

                list.Add(itemObj);
            }
            return list;
        }

        private IEnumerable<Device> GetAllDevices(Project project)
        {
            var devices = new List<Device>();
            if (project == null) return devices;

            try 
            {
                foreach (Device d in project.Devices)
                {
                    devices.Add(d);
                }
                
                foreach (DeviceUserGroup group in project.DeviceGroups)
                {
                    GetDevicesFromGroup(group, devices);
                }

                if (project.UngroupedDevicesGroup != null)
                {
                    GetDevicesFromUngroupedGroup(project.UngroupedDevicesGroup, devices);
                }
            }
            catch (Exception)
            {
                // Silently continue or log if needed
            }

            return devices;
        }

        private void GetDevicesFromGroup(DeviceUserGroup group, List<Device> devices)
        {
            foreach (Device d in group.Devices)
            {
                devices.Add(d);
            }
            
            foreach (DeviceUserGroup subGroup in group.Groups)
                GetDevicesFromGroup(subGroup, devices);
        }

        private void GetDevicesFromUngroupedGroup(dynamic group, List<Device> devices)
        {
            foreach (Device d in group.Devices)
            {
                devices.Add(d);
            }

            foreach (var subGroup in group.Groups)
                GetDevicesFromUngroupedGroup(subGroup, devices);
        }

        private Dictionary<string, string> BuildIpToDeviceMap(Project project)
        {
            var map = new Dictionary<string, string>();
            var devices = GetAllDevices(project);

            foreach (var device in devices)
            {
                // Determine the "Preferred Name" for this device.
                // For GSD devices, the root name is generic (GSD device_X).
                // The "Real" name is often on a Head Module (HM) item item.
                string preferredName = device.Name;
                string hmName = FindHeadModuleName(device.DeviceItems);
                if (!string.IsNullOrEmpty(hmName))
                {
                    preferredName = hmName;
                }

                MapDeviceIpsRecursive(device.DeviceItems, preferredName, map);
            }
            return map;
        }

        private string FindHeadModuleName(DeviceItemComposition items)
        {
            foreach (DeviceItem item in items)
            {
                // In logs we saw Class: HM for the items with the correct names
                if (item.Classification.ToString().Equals("HM", StringComparison.OrdinalIgnoreCase))
                {
                    return item.Name;
                }
                
                // Recurse (shallowly? usually HM is top level or near top)
                string found = FindHeadModuleName(item.DeviceItems);
                if (found != null) return found;
            }
            return null;
        }

        private void MapDeviceIpsRecursive(DeviceItemComposition items, string deviceName, Dictionary<string, string> map)
        {
            foreach (DeviceItem item in items)
            {
                // ... (rest of logic uses 'deviceName' which is now the preferred name)
                
                try
                {
                    // File.AppendAllText("tia_debug_v2.log", $"[Scan] ...\n");

                    var netInterface = item.GetService<Siemens.Engineering.HW.Features.NetworkInterface>();
                    if (netInterface != null)
                    {
                        foreach (var node in netInterface.Nodes)
                        {
                            try
                            {
                                var ip = node.GetAttribute("Address");
                                if (ip != null)
                                {
                                    string ipStr = ip.ToString();
                                    if (!string.IsNullOrEmpty(ipStr) && !map.ContainsKey(ipStr))
                                    {
                                        map[ipStr] = deviceName;
                                    }
                                }
                            }
                            catch {}
                        }
                    }
                }
                catch {}
                
                MapDeviceIpsRecursive(item.DeviceItems, deviceName, map);
            }
        }

        public string ListNetworks()
        {
            if (_currentProject == null) return "[]";
            
            var list = new List<object>();
            try
            {
                var ipMap = BuildIpToDeviceMap(_currentProject);

                foreach (Subnet subnet in _currentProject.Subnets)
                {
                    var subnetObj = new Dictionary<string, object>
                    {
                        { "SubnetName", subnet.Name },
                        { "Type", subnet.GetType().Name },
                        { "Nodes", new List<object>() }
                    };

                    var nodesList = (List<object>)subnetObj["Nodes"];

                    foreach (Node node in subnet.Nodes)
                    {
                        var nodeObj = new Dictionary<string, object>();
                        string ip = null;
                        
                        try 
                        { 
                            var ipAttr = node.GetAttribute("Address"); 
                            if(ipAttr != null) 
                            { 
                                ip = ipAttr.ToString();
                                nodeObj["Address"] = ip; 
                            }
                        } catch {}
                        
                        try { var mask = node.GetAttribute("SubnetMask"); if(mask != null) nodeObj["SubnetMask"] = mask; } catch {}

                        // Enhanced Context Resolution
                        string deviceType = "Unknown";
                        string articleNumber = null;
                        string cpuName = null;
                        string stationName = null;
                        string resolvedName = null;

                        if (ip != null && ipMap.ContainsKey(ip))
                        {
                             resolvedName = ipMap[ip];
                        }

                        try
                        {
                            IEngineeringObject parent = node.Parent;
                            while (parent != null)
                            {
                                if (parent is DeviceItem di)
                                {
                                    string cls = di.Classification.ToString();
                                    if (cls.Equals("CPU", StringComparison.OrdinalIgnoreCase) || cls.Equals("HMI", StringComparison.OrdinalIgnoreCase))
                                    {
                                        cpuName = di.Name;
                                        deviceType = cls;
                                        try { articleNumber = di.GetAttribute("ArticleNumber")?.ToString() ?? di.GetAttribute("OrderNumber")?.ToString(); } catch {}
                                    }
                                    
                                    if (!nodeObj.ContainsKey("InterfaceName"))
                                    {
                                        nodeObj["InterfaceName"] = di.Name;
                                    }
                                }
                                else if (parent is Device dev)
                                {
                                    stationName = dev.Name;
                                    if (deviceType == "Unknown") deviceType = GetDeviceCategory(dev.TypeIdentifier);
                                    break;
                                }
                                parent = parent.Parent;
                            }
                        }
                        catch {}

                        if (!string.IsNullOrEmpty(resolvedName))
                        {
                             if (stationName != null && resolvedName == stationName && !string.IsNullOrEmpty(cpuName))
                                 nodeObj["DeviceName"] = cpuName;
                             else
                                 nodeObj["DeviceName"] = resolvedName;
                        }
                        else
                        {
                            nodeObj["DeviceName"] = cpuName ?? stationName ?? "Unknown";
                        }

                        nodeObj["DeviceType"] = deviceType;
                        if (!string.IsNullOrEmpty(articleNumber)) nodeObj["ArticleNumber"] = articleNumber;
                        if (stationName != null && nodeObj["DeviceName"].ToString() != stationName) nodeObj["StationName"] = stationName;

                        nodesList.Add(nodeObj);
                    }
                    
                    list.Add(subnetObj);
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Error = ex.Message });
            }
            
            return JsonConvert.SerializeObject(list, Formatting.Indented);
        }

        public string ListPlcBlocks(string deviceName)
        {
            if (_currentProject == null) return "[]";
            
            DeviceItem plcItem = FindDeviceItem(_currentProject, deviceName);
            if (plcItem == null) return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' not found." });
            
            // Find SoftwareContainer info
            var softwareContainer = plcItem.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
            if (softwareContainer == null || softwareContainer.Software == null)
            {
                return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' does not contain software (or is not a PLC)." });
            }

            var software = softwareContainer.Software as PlcSoftware;
            if (software == null) return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' software is not PlcSoftware." });

            var result = new Dictionary<string, object>
            {
                { "Device", deviceName },
                { "Blocks", GetBlockGroupHierarchy(software.BlockGroup) }
            };
            
            return JsonConvert.SerializeObject(result, Formatting.Indented);
        }

        private List<object> GetBlockGroupHierarchy(PlcBlockGroup group)
        {
            var list = new List<object>();
            foreach (dynamic block in group.Blocks)
            {
                string blockType = block.GetType().Name;
                if (blockType.Length <= 3) blockType = blockType.ToUpper();

                var blockObj = new Dictionary<string, object>
                {
                    { "Name", block.Name },
                    { "Type", blockType },
                    { "Number", block.Number }
                };

                string description = "";
                try { description = GetFirstComment(block.Comment); } catch {}
                
                if (string.IsNullOrEmpty(description))
                {
                    try
                    {
                        var attr = block.GetAttribute("Description");
                        if (attr != null) description = attr.ToString();
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(description))
                {
                    blockObj["Description"] = description;
                }

                list.Add(blockObj);
            }
            foreach (var childGroup in group.Groups)
            {
                list.Add(new
                {
                    GroupName = childGroup.Name,
                    Blocks = GetBlockGroupHierarchy(childGroup)
                });
            }
            return list;
        }
        
        private DeviceItem FindDeviceItem(Project project, string name)
        {
             foreach (Device device in GetAllDevices(project))
             {
                 if (device.Name == name) 
                 {
                     // Deep search for a DeviceItem with this name
                     // Some devices have the software container on the root device item, some on a child.
                 }
                 
                 // Deep search for a DeviceItem with this name
                 var found = FindDeviceItemRecursive(device.DeviceItems, name);
                 if (found != null) return found;
             }
             return null;
        }

        private DeviceItem FindDeviceItemRecursive(DeviceItemComposition items, string name)
        {
             foreach (DeviceItem item in items)
             {
                 if (item.Name == name) return item;
                 var found = FindDeviceItemRecursive(item.DeviceItems, name);
                 if (found != null) return found;
             }
             return null;
        }

        public string ListPlcTags(string deviceName)
        {
            if (_currentProject == null) return "[]";
            
            DeviceItem plcItem = FindDeviceItem(_currentProject, deviceName);
            if (plcItem == null) return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' not found." });
            
            var softwareContainer = plcItem.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
            if (softwareContainer == null || softwareContainer.Software == null)
            {
                 return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' does not contain software." });
            }
            
            var software = softwareContainer.Software as PlcSoftware;
            if (software == null) return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' software is not PlcSoftware." });

            var result = new Dictionary<string, object>
            {
                { "Device", deviceName },
                { "Tags", GetTagTableGroupHierarchy(software.TagTableGroup) }
            };
            
            return JsonConvert.SerializeObject(result, Formatting.Indented);
        }

        public string ListConnectedHardware(string deviceName)
        {
            // Use Console.Error.WriteLine for logs to avoid breaking MCP JSON-RPC protocol on stdout
            void LogDebug(string msg) { Console.Error.WriteLine($"DEBUG_HW: {msg}"); }

            LogDebug("--- ListConnectedHardware Started ---");
            LogDebug($"Targeting device: {(string.IsNullOrEmpty(deviceName) ? "ALL" : deviceName)}");

            if (_currentProject == null)
            {
                LogDebug("currentProject is NULL. Returning empty.");
                return "[]";
            }

            // 1. Identify Target PLCs (Controllers)
            var potentialControllers = new List<DeviceItem>();
            var allDeviceItems = new List<DeviceItem>();

            // Helper to gather all items
            void CollectItems(DeviceItemComposition items, List<DeviceItem> list)
            {
                foreach(var item in items)
                {
                    list.Add(item);
                    CollectItems(item.DeviceItems, list);
                }
            }

            foreach (var d in GetAllDevices(_currentProject))
            {
                LogDebug($"Root Device Scan: {d.Name}");
                CollectItems(d.DeviceItems, allDeviceItems);
            }

            if (string.IsNullOrEmpty(deviceName))
            {
                potentialControllers.AddRange(allDeviceItems);
            }
            else
            {
                // Filter allDeviceItems for the specific name
                foreach(var item in allDeviceItems)
                {
                    if (item.Name == deviceName) 
                    {
                        potentialControllers.Add(item);
                    }
                }
                
                if (potentialControllers.Count == 0)
                {
                     var found = FindDeviceItem(_currentProject, deviceName);
                     if (found != null)
                     {
                         potentialControllers.Add(found);
                         CollectItems(found.DeviceItems, potentialControllers);
                     }
                }
            }

            if (potentialControllers.Count == 0 && !string.IsNullOrEmpty(deviceName)) 
            {
                LogDebug($"Device '{deviceName}' not found.");
                return JsonConvert.SerializeObject(new { Error = $"Device '{deviceName}' not found." });
            }

            // Helper class to avoid 'dynamic' and Microsoft.CSharp dependency
            var systemMap = new Dictionary<string, HardwareSystem>();
            var resultList = new List<HardwareSystem>();

            // 2. Find IO Systems owned by controllers
            foreach (var item in potentialControllers)
            {
                var netInterface = item.GetService<Siemens.Engineering.HW.Features.NetworkInterface>();
                if (netInterface == null) continue;

                try
                {
                    foreach (var ioController in netInterface.IoControllers)
                    {
                        if (ioController.IoSystem == null) continue;

                        var ioSystem = ioController.IoSystem;
                        string sysName = ioSystem.Name;

                        LogDebug($"Found IO System: '{sysName}' on Controller: '{item.Name}'");

                        if (systemMap.ContainsKey(sysName)) continue;

                        // Get IP/Address safely
                        string address = "";
                        try {
                            if (netInterface.Nodes.Count > 0)
                                address = netInterface.Nodes[0].GetAttribute("Address")?.ToString();
                        } catch {}

                        // Create System Entry
                        var systemObj = new HardwareSystem
                        {
                            ControllerName = item.Name,
                            InterfaceAddress = address,
                            SystemName = sysName,
                            Type = "Profinet",
                            Devices = new List<object>()
                        };

                        systemMap[sysName] = systemObj;
                        resultList.Add(systemObj);
                    }
                }
                catch (Exception ex) { LogDebug($"Error getting IO Controllers: {ex.Message}"); }
            }

            LogDebug($"Total AllDeviceItems to scan: {allDeviceItems.Count}");
            
            // 3. Scan Root devices to find who is connected to these systems
            if (systemMap.Count > 0)
            {
                foreach (var device in GetAllDevices(_currentProject))
                {
                    // DEBUG: If generic name, dump hierarchy to find potential real name
                    if (device.Name.StartsWith("GSD device"))
                    {
                        LogDebug($"DUMPING HIERARCHY FOR: {device.Name}");
                        void Dump(DeviceItemComposition items, string indent)
                        {
                            foreach(var itm in items)
                            {
                                LogDebug($"{indent}- Name: '{itm.Name}', Class: {itm.Classification}");
                                Dump(itm.DeviceItems, indent + "  ");
                            }
                        }
                        Dump(device.DeviceItems, "  ");
                    }

                    var foundInterfaces = new List<Tuple<string, string, string>>(); // Address, SystemName, Classification
                    string bestName = device.Name; // Default to root name

                    void ScanForInterfaces(DeviceItemComposition items) 
                    {
                        foreach(var itm in items) 
                        {
                            var ni = itm.GetService<Siemens.Engineering.HW.Features.NetworkInterface>();
                            if(ni != null) 
                            {
                                foreach(var conn in ni.IoConnectors) 
                                {
                                    if(conn.ConnectedToIoSystem != null) 
                                    {
                                        string addr = "";
                                        try { 
                                            if(ni.Nodes.Count > 0) 
                                                addr = ni.Nodes[0].GetAttribute("Address")?.ToString(); 
                                        } catch {}
                                        foundInterfaces.Add(Tuple.Create(addr, conn.ConnectedToIoSystem.Name, itm.Classification.ToString()));
                                    }
                                }
                            }
                            ScanForInterfaces(itm.DeviceItems);
                        }
                    }

                    ScanForInterfaces(device.DeviceItems);

                    foreach(var info in foundInterfaces) 
                    {
                        string addr = info.Item1;
                        string sysName = info.Item2;
                        
                        if(systemMap.ContainsKey(sysName)) 
                        {
                            var sysObj = systemMap[sysName];
                            
                            // For GSD devices, the root Device.Name is generic (e.g. "GSD device_1")
                            // The user-visible name is on the Head Module (HM) child item.
                            string displayName = device.Name;
                            if (displayName.StartsWith("GSD device"))
                            {
                                string hmName = FindHeadModuleName(device.DeviceItems);
                                if (!string.IsNullOrEmpty(hmName))
                                {
                                    displayName = hmName;
                                }
                            }
                            
                            sysObj.Devices.Add(new 
                            { 
                                Name = displayName,
                                Address = addr, 
                                Type = "IoDevice" 
                            });
                            LogDebug($"MATCH: Device '{displayName}' (Root: {device.Name}) -> System '{sysName}'");
                        }
                    }
                }
            }
            else
            {
                LogDebug("No IO Systems found to map against.");
            }

            return JsonConvert.SerializeObject(resultList, Formatting.Indented);
        }

        private class HardwareSystem
        {
            public string ControllerName { get; set; }
            public string InterfaceAddress { get; set; }
            public string SystemName { get; set; }
            public string Type { get; set; }
            public List<object> Devices { get; set; }
        }
        
        private List<object> GetTagTableGroupHierarchy(PlcTagTableGroup group)
        {
            var list = new List<object>();
            foreach (var table in group.TagTables)
            {
                var tableObj = new
                {
                    TableName = table.Name,
                    Tags = new List<object>()
                };
                
                var tagList = new List<object>();
                foreach (var tag in table.Tags)
                {
                    tagList.Add(new
                    {
                        Name = tag.Name,
                        DataType = tag.DataTypeName,
                        Address = tag.LogicalAddress,
                        Comment = GetFirstComment(tag.Comment)
                    });
                }
                // Using reflection or dynamic to add property to anonymous type is hard, so just creating clean structure
                list.Add(new { Table = table.Name, Tags = tagList });
            }
            foreach (var childGroup in group.Groups)
            {
                list.Add(new
                {
                    GroupName = childGroup.Name,
                    Content = GetTagTableGroupHierarchy(childGroup)
                });
            }
            return list;
        }

        private string GetFirstComment(MultilingualText text)
        {
            if (text == null) return "";
            // Try to find any text item
            foreach (var item in text.Items)
            {
                if (!string.IsNullOrEmpty(item.Text)) return item.Text;
            }
            return "";
        }

        public string ListHmiScreens(string deviceName)
        {
            return "Tool 'get_hmi_screens' is temporarily unavailable due to a build configuration issue.";
            /*
            if (_currentProject == null) return "No project open.";
            
            DeviceItem hmiItem = FindDeviceItem(_currentProject, deviceName);
            // If the user provided the top-level device name (e.g. "HMI_1"), we might need to drill down to the item with HmiTarget.
            // Often HmiTarget is on the same item, or a child.
            
            if (hmiItem == null) return $"Device '{deviceName}' not found.";
            
            // Try to get HmiTarget directly
            Siemens.Engineering.Hmi.HmiTarget hmiTarget = hmiItem.GetService<Siemens.Engineering.Hmi.HmiTarget>();
            
            // If not found, search children
            if (hmiTarget == null)
            {
                hmiTarget = FindHmiTargetRecursive(hmiItem);
            }
            
            if (hmiTarget == null) return $"Device '{deviceName}' (or its children) is not an HMI Target.";

            var result = new System.Text.StringBuilder();
            result.AppendLine($"HMI Screens in {deviceName}:");
            
            ListScreenFolder(hmiTarget.ScreenFolder, result, "");
            
            return result.ToString();
            */
        }
        
        /*
        private Siemens.Engineering.Hmi.HmiTarget FindHmiTargetRecursive(DeviceItem item)
        {
            var target = item.GetService<Siemens.Engineering.Hmi.HmiTarget>();
            if (target != null) return target;
            
            foreach(var child in item.DeviceItems)
            {
                target = FindHmiTargetRecursive(child);
                if (target != null) return target;
            }
            return null;
        }
        */

        private void ListScreenFolder(ScreenFolder folder, System.Text.StringBuilder sb, string indent)
        {
            foreach (var screen in folder.Screens)
            {
                sb.AppendLine($"{indent}- [Screen] {screen.Name}");
            }
            foreach (var childFolder in folder.Folders)
            {
                sb.AppendLine($"{indent}[Folder] {childFolder.Name}");
                ListScreenFolder(childFolder, sb, indent + "  ");
            }
        }

        public string AddHardwareDevice(string typeIdentifier, string deviceName, string version)
        {
            if (_currentProject == null) return "No project open.";
            try
            {
                // typeIdentifier is usually "OrderNumber:6ES7..."
                // For PLCs, we add to the DeviceComposition.
                Device device = _currentProject.Devices.CreateWithItem(typeIdentifier, deviceName, deviceName);
                return $"Successfully added hardware device: {deviceName} ({typeIdentifier})";
            }
            catch (Exception ex)
            {
                return $"Error adding hardware device: {ex.Message}";
            }
        }

        public string ImportPlcBlock(string deviceName, string xmlPath, string groupPath = null, bool overwrite = true)
        {
            if (_currentProject == null) return "No project open.";
            try
            {
                PlcSoftware software = FindPlcSoftware(deviceName, out string softwareError);
                if (software == null) return softwareError;

                FileInfo xmlFile = new FileInfo(xmlPath);
                if (!xmlFile.Exists) return $"XML file not found: {xmlPath}";

                PlcBlockGroup targetGroup = software.BlockGroup;
                string resolvedGroupPath = "Program blocks";

                if (!string.IsNullOrWhiteSpace(groupPath))
                {
                    targetGroup = ResolveOrCreateBlockGroup(software.BlockGroup, groupPath, out resolvedGroupPath);
                }
                else
                {
                    string xmlBlockName = ExtractBlockNameFromXml(xmlFile.FullName);
                    if (!string.IsNullOrEmpty(xmlBlockName))
                    {
                        var existingGroup = FindExistingBlockGroup(software.BlockGroup, xmlBlockName);
                        if (existingGroup != null)
                        {
                            targetGroup = existingGroup.Item1;
                            resolvedGroupPath = existingGroup.Item2;
                        }
                    }
                }

                ImportOptions importOption = overwrite ? ImportOptions.Override : ImportOptions.None;
                PlcBlockComposition blocks = targetGroup.Blocks;
                IList<PlcBlock> importedBlocks = blocks.Import(xmlFile, importOption);

                string importedNames = importedBlocks.Count > 0
                    ? " [" + string.Join(", ", importedBlocks.Select(b => b.Name)) + "]"
                    : "";

                return $"Successfully imported {importedBlocks.Count} block(s){importedNames} to '{deviceName}' in '{resolvedGroupPath}' ({importOption}).";
            }
            catch (Exception ex)
            {
                return $"Error importing PLC block: {ex.Message}";
            }
        }

        private static string ExtractBlockNameFromXml(string xmlPath)
        {
            try
            {
                XDocument doc = XDocument.Load(xmlPath);
                XElement root = doc.Root;
                if (root == null) return null;

                XElement blockEl = root.Elements()
                    .FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.OrdinalIgnoreCase));
                if (blockEl == null) return null;

                XElement attrList = blockEl.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
                XElement nameEl = attrList?.Elements().FirstOrDefault(e => e.Name.LocalName == "Name");
                return nameEl?.Value?.Trim();
            }
            catch
            {
                return null;
            }
        }

        private Tuple<PlcBlockGroup, string> FindExistingBlockGroup(PlcBlockGroup rootGroup, string blockName)
        {
            // Priority 1: exact name match
            var exact = FindExistingBlockGroupRecursive(rootGroup, "Program blocks", blockName, StringComparison.Ordinal);
            if (exact != null) return exact;

            // Priority 2: case-insensitive name match
            return FindExistingBlockGroupRecursive(rootGroup, "Program blocks", blockName, StringComparison.OrdinalIgnoreCase);
        }

        private Tuple<PlcBlockGroup, string> FindExistingBlockGroupRecursive(PlcBlockGroup group, string currentPath, string blockName, StringComparison comparison)
        {
            if (group == null) return null;

            foreach (PlcBlock block in group.Blocks)
            {
                if (string.Equals(block.Name, blockName, comparison))
                {
                    return Tuple.Create(group, currentPath);
                }
            }

            foreach (PlcBlockUserGroup childGroup in group.Groups)
            {
                var found = FindExistingBlockGroupRecursive(childGroup, $"{currentPath}/{childGroup.Name}", blockName, comparison);
                if (found != null) return found;
            }

            return null;
        }

        private PlcBlockGroup ResolveOrCreateBlockGroup(PlcBlockSystemGroup rootGroup, string groupPath, out string resolvedPath)
        {
            var segments = groupPath
                .Replace('\\', '/')
                .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

            // Allow optional leading "Program blocks" prefix
            if (segments.Count > 0 && string.Equals(segments[0], "Program blocks", StringComparison.OrdinalIgnoreCase))
            {
                segments.RemoveAt(0);
            }

            PlcBlockGroup current = rootGroup;
            resolvedPath = "Program blocks";

            foreach (string segment in segments)
            {
                PlcBlockUserGroup next = current.Groups.Find(segment)
                    ?? current.Groups.FirstOrDefault(g => string.Equals(g.Name, segment, StringComparison.OrdinalIgnoreCase))
                    ?? current.Groups.Create(segment);

                current = next;
                resolvedPath += "/" + next.Name;
            }

            return current;
        }

        public string ExportPlcBlock(string deviceName, string blockName, string outputPath = null, string format = "raw", string exportOptions = "WithDefaults")
        {
            if (_currentProject == null)
            {
                return JsonConvert.SerializeObject(new { Error = "No project is currently open in TIA Portal." });
            }

            if (string.IsNullOrWhiteSpace(deviceName))
            {
                return JsonConvert.SerializeObject(new { Error = "Parameter 'device_name' is required." });
            }

            if (string.IsNullOrWhiteSpace(blockName))
            {
                return JsonConvert.SerializeObject(new { Error = "Parameter 'block_name' is required." });
            }

            string normalizedFormat = string.IsNullOrWhiteSpace(format) ? "raw" : format.Trim().ToLowerInvariant();
            if (normalizedFormat == "xml") normalizedFormat = "raw";
            if (normalizedFormat != "raw" && normalizedFormat != "parsed" && normalizedFormat != "source")
            {
                return JsonConvert.SerializeObject(new
                {
                    Error = $"Invalid format '{format}'. Supported formats: 'raw' (or 'xml'), 'parsed', 'source'."
                });
            }

            if (!TryParseExportOptions(exportOptions, out ExportOptions parsedOptions, out string optionsError))
            {
                return JsonConvert.SerializeObject(new { Error = optionsError });
            }

            PlcSoftware software = FindPlcSoftware(deviceName, out string softwareError);
            if (software == null)
            {
                return JsonConvert.SerializeObject(new { Error = softwareError });
            }

            var blockMatch = FindPlcBlock(software, blockName, out List<string> suggestions);
            if (blockMatch == null)
            {
                var errObj = new Dictionary<string, object>
                {
                    { "Error", $"Block '{blockName}' not found in PLC '{deviceName}'." }
                };
                if (suggestions != null && suggestions.Count > 0)
                {
                    errObj["Suggestions"] = suggestions;
                }
                return JsonConvert.SerializeObject(errObj, Formatting.Indented);
            }

            PlcBlock block = blockMatch.Item1;
            string groupPath = blockMatch.Item2;

            var blockMeta = new Dictionary<string, object>
            {
                { "Device", deviceName },
                { "Name", block.Name },
                { "Type", block.GetType().Name },
                { "Number", block.Number },
                { "ProgrammingLanguage", block.ProgrammingLanguage.ToString() },
                { "GroupPath", groupPath },
                { "IsConsistent", block.IsConsistent },
                { "IsKnowHowProtected", block.IsKnowHowProtected },
                { "MemoryLayout", block.MemoryLayout.ToString() }
            };

            if (block.IsKnowHowProtected)
            {
                return JsonConvert.SerializeObject(new
                {
                    Error = $"Block '{block.Name}' is Know-How Protected and cannot be exported via TIA Openness until unlocked in TIA Portal.",
                    Block = blockMeta
                }, Formatting.Indented);
            }

            bool isTempFile = string.IsNullOrWhiteSpace(outputPath);
            string ext = normalizedFormat == "source" ? ".scl" : ".xml";
            string targetPath = isTempFile
                ? Path.Combine(Path.GetTempPath(), $"tiamcp_export_{Guid.NewGuid():N}{ext}")
                : Path.GetFullPath(outputPath);

            try
            {
                string parentDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                // TIA Openness throws if the export target file already exists
                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                FileInfo targetFile = new FileInfo(targetPath);

                if (normalizedFormat == "source")
                {
                    try
                    {
                        software.ExternalSourceGroup.GenerateSource(
                            new IGenerateSource[] { block },
                            targetFile,
                            GenerateOptions.None);
                    }
                    catch (Exception ex)
                    {
                        return JsonConvert.SerializeObject(new
                        {
                            Error = $"Native source generation failed for '{block.Name}' ({block.ProgrammingLanguage}): {ex.Message}",
                            Hint = "External source generation only supports SCL, STL, and DB blocks. Use format='raw' or format='parsed' for LAD/FBD/GRAPH blocks.",
                            Block = blockMeta
                        }, Formatting.Indented);
                    }

                    string sourceText = File.ReadAllText(targetPath);
                    if (!isTempFile)
                    {
                        return $"// Saved to: {targetPath}\n{sourceText}";
                    }
                    return sourceText;
                }

                // SimaticML XML export (supports LAD, FBD, SCL, STL, DB, GRAPH, etc.)
                try
                {
                    block.Export(targetFile, parsedOptions);
                }
                catch (Exception exportEx)
                {
                    // Fallback for Technology Object DBs (e.g. PID_Compact, PID_Temp) if XML export is restricted
                    if (block is TechnologicalInstanceDB toDbFallback)
                    {
                        var toParams = ExtractTechnologicalParameters(toDbFallback);
                        if (toParams.Count > 0)
                        {
                            return JsonConvert.SerializeObject(new
                            {
                                Block = blockMeta,
                                Note = $"SimaticML XML export was not supported for this Technology Object ({exportEx.Message}); extracted live TechnologicalParameters instead.",
                                TechnologicalParameters = toParams
                            }, Formatting.Indented);
                        }
                    }

                    string hint = !block.IsConsistent
                        ? "Block is currently inconsistent (IsConsistent=false). Compile the block in TIA Portal and retry."
                        : "Verify the block is compiled and supported for XML export in your TIA Portal version.";

                    return JsonConvert.SerializeObject(new
                    {
                        Error = $"Error exporting block '{block.Name}': {exportEx.Message}",
                        Hint = hint,
                        Block = blockMeta
                    }, Formatting.Indented);
                }

                string xmlContent = File.ReadAllText(targetPath);
                if (!isTempFile)
                {
                    blockMeta["SavedTo"] = targetPath;
                }

                if (normalizedFormat == "parsed")
                {
                    var parsed = SimaticMlParser.Parse(xmlContent, blockMeta);
                    if (block is TechnologicalInstanceDB toDb)
                    {
                        var toParams = ExtractTechnologicalParameters(toDb);
                        if (toParams.Count > 0)
                        {
                            parsed["TechnologicalParameters"] = toParams;
                        }
                    }
                    return JsonConvert.SerializeObject(parsed, Formatting.Indented);
                }

                // format == "raw": return exact SimaticML XML without JSON escaping bloat
                if (!isTempFile)
                {
                    return xmlContent + $"\n<!-- Exported to: {targetPath} -->";
                }
                return xmlContent;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new
                {
                    Error = $"Unexpected error exporting block '{block.Name}': {ex.Message}",
                    Block = blockMeta
                }, Formatting.Indented);
            }
            finally
            {
                if (isTempFile)
                {
                    try
                    {
                        if (File.Exists(targetPath)) File.Delete(targetPath);
                    }
                    catch { }
                }
            }
        }

        private PlcSoftware FindPlcSoftware(string deviceName, out string error)
        {
            error = null;

            // 1. Direct DeviceItem match (existing convention)
            DeviceItem plcItem = FindDeviceItem(_currentProject, deviceName);
            if (plcItem != null)
            {
                var sw = ExtractPlcSoftware(plcItem);
                if (sw != null) return sw;

                sw = FindPlcSoftwareRecursive(plcItem.DeviceItems);
                if (sw != null) return sw;
            }

            // 2. Fallback: match by root Device (station) name, exact then case-insensitive
            var allDevices = GetAllDevices(_currentProject).ToList();
            var matchingDevice = allDevices.FirstOrDefault(d => string.Equals(d.Name, deviceName, StringComparison.Ordinal))
                ?? allDevices.FirstOrDefault(d => string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase));

            if (matchingDevice != null)
            {
                var sw = FindPlcSoftwareRecursive(matchingDevice.DeviceItems);
                if (sw != null) return sw;

                error = $"Device '{deviceName}' does not contain PlcSoftware.";
                return null;
            }

            // 3. Fallback: case-insensitive DeviceItem match across all devices
            foreach (var d in allDevices)
            {
                var item = FindDeviceItemRecursiveIgnoreCase(d.DeviceItems, deviceName);
                if (item != null)
                {
                    var sw = ExtractPlcSoftware(item) ?? FindPlcSoftwareRecursive(item.DeviceItems);
                    if (sw != null) return sw;
                }
            }

            error = plcItem != null
                ? $"Device '{deviceName}' does not contain PlcSoftware."
                : $"Device '{deviceName}' not found.";
            return null;
        }

        private PlcSoftware ExtractPlcSoftware(DeviceItem item)
        {
            try
            {
                var container = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                return container?.Software as PlcSoftware;
            }
            catch
            {
                return null;
            }
        }

        private PlcSoftware FindPlcSoftwareRecursive(DeviceItemComposition items)
        {
            foreach (DeviceItem item in items)
            {
                var sw = ExtractPlcSoftware(item);
                if (sw != null) return sw;

                var childSw = FindPlcSoftwareRecursive(item.DeviceItems);
                if (childSw != null) return childSw;
            }
            return null;
        }

        private DeviceItem FindDeviceItemRecursiveIgnoreCase(DeviceItemComposition items, string name)
        {
            foreach (DeviceItem item in items)
            {
                if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) return item;
                var found = FindDeviceItemRecursiveIgnoreCase(item.DeviceItems, name);
                if (found != null) return found;
            }
            return null;
        }

        private Tuple<PlcBlock, string> FindPlcBlock(PlcSoftware software, string blockName, out List<string> suggestions)
        {
            var allBlocks = new List<Tuple<PlcBlock, string>>();

            // 1. User program blocks & nested user groups
            CollectBlocksFromGroup(software.BlockGroup, "Program blocks", allBlocks);

            // 2. System block groups (e.g., Program resources -> PID_Compact / IEC_Timer DBs)
            try
            {
                foreach (PlcSystemBlockGroup sysGroup in software.BlockGroup.SystemBlockGroups)
                {
                    CollectBlocksFromSystemGroup(sysGroup, $"System blocks/{sysGroup.Name}", allBlocks);
                }
            }
            catch { }

            // 3. Technology objects (e.g., PID_Compact_1, PID_Temp_1, Motion TO DBs)
            try
            {
                if (software.TechnologicalObjectGroup != null)
                {
                    foreach (TechnologicalInstanceDB toDb in software.TechnologicalObjectGroup.TechnologicalObjects)
                    {
                        if (!allBlocks.Any(b => ReferenceEquals(b.Item1, toDb) || string.Equals(b.Item1.Name, toDb.Name, StringComparison.Ordinal)))
                        {
                            allBlocks.Add(Tuple.Create((PlcBlock)toDb, "Technology objects"));
                        }
                    }
                }
            }
            catch { }

            suggestions = new List<string>();

            // Priority 1: exact name match
            var exact = allBlocks.FirstOrDefault(b => string.Equals(b.Item1.Name, blockName, StringComparison.Ordinal));
            if (exact != null) return exact;

            // Priority 2: case-insensitive name match
            var ci = allBlocks.FirstOrDefault(b => string.Equals(b.Item1.Name, blockName, StringComparison.OrdinalIgnoreCase));
            if (ci != null) return ci;

            // Priority 3: designator match like "OB1", "FB10", "FC5", "DB100", "FB 10"
            var m = Regex.Match(blockName.Trim(), @"^(OB|FB|FC|DB)\s*(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[2].Value, out int num))
            {
                string prefix = m.Groups[1].Value.ToUpperInvariant();
                var byNum = allBlocks.FirstOrDefault(b =>
                    b.Item1.Number == num &&
                    string.Equals(GetBlockTypePrefix(b.Item1), prefix, StringComparison.OrdinalIgnoreCase));
                if (byNum != null) return byNum;
            }

            // Build helpful suggestions
            string queryLower = blockName.Trim().ToLowerInvariant();
            suggestions = allBlocks
                .Where(b => b.Item1.Name.ToLowerInvariant().Contains(queryLower))
                .Select(b => $"{b.Item1.Name} ({GetBlockTypePrefix(b.Item1)}{b.Item1.Number})")
                .Take(10)
                .ToList();

            return null;
        }

        private void CollectBlocksFromGroup(PlcBlockGroup group, string path, List<Tuple<PlcBlock, string>> result)
        {
            if (group == null) return;
            foreach (PlcBlock block in group.Blocks)
            {
                result.Add(Tuple.Create(block, path));
            }
            foreach (PlcBlockUserGroup childGroup in group.Groups)
            {
                CollectBlocksFromGroup(childGroup, $"{path}/{childGroup.Name}", result);
            }
        }

        private void CollectBlocksFromSystemGroup(PlcSystemBlockGroup group, string path, List<Tuple<PlcBlock, string>> result)
        {
            if (group == null) return;
            foreach (PlcBlock block in group.Blocks)
            {
                result.Add(Tuple.Create(block, path));
            }
            foreach (PlcSystemBlockGroup childGroup in group.Groups)
            {
                CollectBlocksFromSystemGroup(childGroup, $"{path}/{childGroup.Name}", result);
            }
        }

        private static string GetBlockTypePrefix(PlcBlock block)
        {
            string typeName = block.GetType().Name;
            if (typeName.EndsWith("DB", StringComparison.OrdinalIgnoreCase) || typeName.IndexOf("DataBlock", StringComparison.OrdinalIgnoreCase) >= 0)
                return "DB";
            if (typeName.Equals("OB", StringComparison.OrdinalIgnoreCase) || typeName.IndexOf("Organization", StringComparison.OrdinalIgnoreCase) >= 0)
                return "OB";
            if (typeName.Equals("FB", StringComparison.OrdinalIgnoreCase) || typeName.IndexOf("FunctionBlock", StringComparison.OrdinalIgnoreCase) >= 0)
                return "FB";
            if (typeName.Equals("FC", StringComparison.OrdinalIgnoreCase) || typeName.Equals("Function", StringComparison.OrdinalIgnoreCase))
                return "FC";
            return typeName.ToUpperInvariant();
        }

        private static bool TryParseExportOptions(string optionStr, out ExportOptions options, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(optionStr))
            {
                options = ExportOptions.WithDefaults;
                return true;
            }

            switch (optionStr.Trim().ToLowerInvariant())
            {
                case "none":
                    options = ExportOptions.None;
                    return true;
                case "withdefaults":
                case "defaults":
                    options = ExportOptions.WithDefaults;
                    return true;
                case "withreadonly":
                case "readonly":
                    options = ExportOptions.WithReadOnly;
                    return true;
                case "all":
                case "withdefaultsandreadonly":
                    options = ExportOptions.WithDefaults | ExportOptions.WithReadOnly;
                    return true;
                default:
                    options = ExportOptions.WithDefaults;
                    error = $"Invalid export_options '{optionStr}'. Supported values: 'WithDefaults', 'None', 'WithReadOnly', 'All'.";
                    return false;
            }
        }

        private static Dictionary<string, object> ExtractTechnologicalParameters(TechnologicalInstanceDB toDb)
        {
            var dict = new Dictionary<string, object>();
            try
            {
                if (toDb?.Parameters == null) return dict;
                foreach (TechnologicalParameter param in toDb.Parameters)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(param.Name) && param.Value != null)
                        {
                            dict[param.Name] = param.Value.ToString();
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return dict;
        }

        public string CreatePlcTagTable(string deviceName, string tableName)
        {
            if (_currentProject == null) return "No project open.";
            try
            {
                DeviceItem plcItem = FindDeviceItem(_currentProject, deviceName);
                if (plcItem == null) return $"Device '{deviceName}' not found.";

                var softwareContainer = plcItem.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                if (softwareContainer == null || softwareContainer.Software == null)
                    return $"Device '{deviceName}' does not contain software.";

                var software = softwareContainer.Software as PlcSoftware;
                if (software == null) return $"Device '{deviceName}' software is not PlcSoftware.";

                PlcTagTableComposition tagTables = software.TagTableGroup.TagTables;
                if (tagTables.Any(t => t.Name == tableName)) return $"Tag table '{tableName}' already exists.";

                tagTables.Create(tableName);
                return $"Successfully created PLC tag table: {tableName}";
            }
            catch (Exception ex)
            {
                return $"Error creating PLC tag table: {ex.Message}";
            }
        }

        public string AddPlcTag(string deviceName, string tableName, string tagName, string dataType, string address)
        {
            if (_currentProject == null) return "No project open.";
            try
            {
                DeviceItem plcItem = FindDeviceItem(_currentProject, deviceName);
                if (plcItem == null) return $"Device '{deviceName}' not found.";

                var softwareContainer = plcItem.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                if (softwareContainer == null || softwareContainer.Software == null)
                    return $"Device '{deviceName}' does not contain software.";

                var software = softwareContainer.Software as PlcSoftware;
                if (software == null) return $"Device '{deviceName}' software is not PlcSoftware.";

                PlcTagTable tagTable = software.TagTableGroup.TagTables.FirstOrDefault(t => t.Name == tableName);
                if (tagTable == null) return $"Tag table '{tableName}' not found.";

                PlcTag tag = tagTable.Tags.Create(tagName);
                tag.DataTypeName = dataType;
                if (!string.IsNullOrEmpty(address))
                {
                    tag.LogicalAddress = address;
                }

                return $"Successfully added tag '{tagName}' to table '{tableName}'.";
            }
            catch (Exception ex)
            {
                return $"Error adding PLC tag: {ex.Message}";
            }
        }

        public void Dispose()

        {
            _tiaPortal?.Dispose();
        }

        private string GetDeviceCategory(string typeIdentifier)
        {
            if (string.IsNullOrEmpty(typeIdentifier)) return "Unknown";

            string lowerIdentifier = typeIdentifier.ToLower();

            if (lowerIdentifier.Contains("cpu") || lowerIdentifier.Contains("plc"))
            {
                return "PLC";
            }
            if (lowerIdentifier.Contains("hmi") || lowerIdentifier.Contains("panel") || lowerIdentifier.Contains("comfort_panel"))
            {
                return "HMI";
            }
            if (lowerIdentifier.Contains("pc_station") || lowerIdentifier.Contains("pc"))
            {
                return "PC Station";
            }
            if (lowerIdentifier.Contains("rt") || lowerIdentifier.Contains("runtime"))
            {
                return "HMI Runtime";
            }

            return "Other";
        }
    }
}
