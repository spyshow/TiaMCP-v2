#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TiaMcpServer.Tia
{
    /// <summary>
    /// Namespace-agnostic parser for Siemens TIA Portal Openness SimaticML XML block exports (V15-V20+).
    /// Extracts block metadata, interface/DB start values (e.g. PID tuning parameters),
    /// LAD/FBD FlgNet instructions, wired operands, scaling constants, CALCULATE math equations,
    /// and reconstructed SCL / STL source code.
    /// </summary>
    public static class SimaticMlParser
    {
        public static Dictionary<string, object> Parse(string xmlContent, Dictionary<string, object> blockMeta = null)
        {
            var result = new Dictionary<string, object>();
            if (blockMeta != null)
            {
                result["Block"] = blockMeta;
            }

            if (string.IsNullOrWhiteSpace(xmlContent))
            {
                result["Error"] = "Exported XML content was empty.";
                return result;
            }

            XDocument doc = XDocument.Parse(xmlContent);
            XElement root = doc.Root;
            if (root == null)
            {
                result["Error"] = "Invalid SimaticML XML: missing root element.";
                return result;
            }

            // Find the main SW.Blocks.* element (e.g. SW.Blocks.OB, SW.Blocks.FB, SW.Blocks.FC, SW.Blocks.GlobalDB, SW.Blocks.InstanceDB, SW.Blocks.ArrayDB)
            XElement blockElement = root.Elements()
                .FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.OrdinalIgnoreCase));

            if (blockElement == null)
            {
                result["RawXmlLength"] = xmlContent.Length;
                result["Warning"] = "No SW.Blocks.* element found in XML.";
                return result;
            }

            XElement attrList = Child(blockElement, "AttributeList");
            if (attrList != null)
            {
                var xmlMeta = new Dictionary<string, object>();
                AddIfPresent(xmlMeta, "XmlBlockElement", blockElement.Name.LocalName);
                AddChildTextIfPresent(xmlMeta, attrList, "Name");
                AddChildTextIfPresent(xmlMeta, attrList, "Number");
                AddChildTextIfPresent(xmlMeta, attrList, "ProgrammingLanguage");
                AddChildTextIfPresent(xmlMeta, attrList, "MemoryLayout");
                AddChildTextIfPresent(xmlMeta, attrList, "InstanceOfName");
                AddChildTextIfPresent(xmlMeta, attrList, "HeaderAuthor");
                AddChildTextIfPresent(xmlMeta, attrList, "HeaderFamily");
                AddChildTextIfPresent(xmlMeta, attrList, "HeaderName");
                AddChildTextIfPresent(xmlMeta, attrList, "HeaderVersion");
                result["XmlMetadata"] = xmlMeta;
            }

            XElement objList = Child(blockElement, "ObjectList");
            if (objList != null)
            {
                string title = ExtractMultilingualText(objList, "Title");
                string comment = ExtractMultilingualText(objList, "Comment");
                if (!string.IsNullOrEmpty(title)) result["Title"] = title;
                if (!string.IsNullOrEmpty(comment)) result["Comment"] = comment;
            }

            // Interface & DB members (including start values / PID tuning parameters / constants)
            XElement interfaceEl = attrList != null ? Child(attrList, "Interface") : null;
            if (interfaceEl != null)
            {
                var sectionsEl = Child(interfaceEl, "Sections");
                if (sectionsEl != null)
                {
                    var interfaceDict = ParseSections(sectionsEl);
                    if (interfaceDict.Count > 0)
                    {
                        result["Interface"] = interfaceDict;
                    }
                }
            }

            // Networks / CompileUnits (LAD, FBD, SCL, STL, GRAPH, etc.)
            var networks = new List<object>();
            if (objList != null)
            {
                int index = 1;
                foreach (var cu in Children(objList, "SW.Blocks.CompileUnit"))
                {
                    networks.Add(ParseCompileUnit(cu, index++));
                }
            }

            if (networks.Count > 0)
            {
                result["NetworkCount"] = networks.Count;
                result["Networks"] = networks;
            }

            result["RawXmlLength"] = xmlContent.Length;
            return result;
        }

        private static Dictionary<string, object> ParseSections(XElement sectionsEl)
        {
            var dict = new Dictionary<string, object>();
            foreach (var section in Children(sectionsEl, "Section"))
            {
                string sectionName = Attr(section, "Name") ?? "Default";
                var members = new List<object>();
                CollectMembers(section, "", members);
                if (members.Count > 0)
                {
                    dict[sectionName] = members;
                }
            }
            return dict;
        }

        private static void CollectMembers(XElement container, string prefix, List<object> output)
        {
            foreach (var member in Children(container, "Member"))
            {
                string name = Attr(member, "Name") ?? "";
                string datatype = Attr(member, "Datatype") ?? "";
                string fullPath = string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";

                string startValue = Child(member, "StartValue")?.Value?.Trim();
                string comment = ExtractMemberComment(member);

                var nestedMembers = Children(member, "Member").ToList();
                var nestedSections = Child(member, "Sections");
                bool hasChildren = nestedMembers.Count > 0 || nestedSections != null;

                // Always emit leaf members, or container members that have a direct start value / comment
                if (!hasChildren || !string.IsNullOrEmpty(startValue) || !string.IsNullOrEmpty(comment))
                {
                    var item = new Dictionary<string, object>
                    {
                        { "Name", fullPath },
                        { "Datatype", datatype }
                    };
                    if (!string.IsNullOrEmpty(startValue)) item["StartValue"] = startValue;
                    if (!string.IsNullOrEmpty(comment)) item["Comment"] = comment;
                    output.Add(item);
                }

                // Recurse into struct/UDT sub-members
                if (nestedMembers.Count > 0)
                {
                    CollectMembers(member, fullPath, output);
                }

                // Recurse into FB/Technology Object multi-instance sections (e.g. PID_Compact Retain.CtrlParams)
                if (nestedSections != null)
                {
                    foreach (var sec in Children(nestedSections, "Section"))
                    {
                        CollectMembers(sec, fullPath, output);
                    }
                }
            }
        }

        private static string ExtractMemberComment(XElement member)
        {
            var commentEl = Child(member, "Comment");
            if (commentEl == null) return "";
            foreach (var mlt in Children(commentEl, "MultiLanguageText"))
            {
                string val = mlt.Value?.Trim();
                if (!string.IsNullOrEmpty(val)) return val;
            }
            return "";
        }

        private static Dictionary<string, object> ParseCompileUnit(XElement cu, int index)
        {
            var net = new Dictionary<string, object>
            {
                { "Network", index }
            };

            var cuObjList = Child(cu, "ObjectList");
            if (cuObjList != null)
            {
                string title = ExtractMultilingualText(cuObjList, "Title");
                string comment = ExtractMultilingualText(cuObjList, "Comment");
                if (!string.IsNullOrEmpty(title)) net["Title"] = title;
                if (!string.IsNullOrEmpty(comment)) net["Comment"] = comment;
            }

            var cuAttrList = Child(cu, "AttributeList");
            if (cuAttrList == null) return net;

            string lang = Child(cuAttrList, "ProgrammingLanguage")?.Value?.Trim();
            if (!string.IsNullOrEmpty(lang)) net["Language"] = lang;

            var netSource = Child(cuAttrList, "NetworkSource");
            if (netSource == null) return net;

            // 1. SCL: StructuredText
            var st = Child(netSource, "StructuredText");
            if (st != null)
            {
                net["SclCode"] = ReconstructStructuredText(st);
                return net;
            }

            // 2. LAD / FBD: FlgNet
            var flgNet = Child(netSource, "FlgNet");
            if (flgNet != null)
            {
                ParseFlgNet(flgNet, net);
                return net;
            }

            // 3. STL: StatementList
            var stl = Child(netSource, "StatementList");
            if (stl != null)
            {
                net["StlCode"] = ReconstructStatementList(stl);
                return net;
            }

            // 4. Fallback for other network types (e.g. GRAPH / CEM): return trimmed inner XML
            var firstChild = netSource.Elements().FirstOrDefault();
            if (firstChild != null)
            {
                net["NetworkSourceType"] = firstChild.Name.LocalName;
                net["RawNetworkSource"] = firstChild.ToString(SaveOptions.DisableFormatting);
            }

            return net;
        }

        private static void ParseFlgNet(XElement flgNet, Dictionary<string, object> net)
        {
            var partsEl = Child(flgNet, "Parts");
            var wiresEl = Child(flgNet, "Wires");

            var accessesByUid = new Dictionary<string, string>();
            var constants = new List<object>();
            var equations = new List<object>();
            var partNodes = new Dictionary<string, Dictionary<string, object>>();
            var partLabels = new Dictionary<string, string>();
            var orderedParts = new List<Dictionary<string, object>>();

            if (partsEl != null)
            {
                foreach (var el in partsEl.Elements())
                {
                    string localName = el.Name.LocalName;
                    string uid = Attr(el, "UId") ?? "";

                    if (localName == "Access")
                    {
                        string formatted = FormatAccess(el, out string constType, out string constValue);
                        if (!string.IsNullOrEmpty(uid))
                        {
                            accessesByUid[uid] = formatted;
                        }
                        if (constValue != null)
                        {
                            var constObj = new Dictionary<string, object>
                            {
                                { "UId", uid },
                                { "Value", constValue }
                            };
                            if (!string.IsNullOrEmpty(constType)) constObj["Type"] = constType;
                            constants.Add(constObj);
                        }
                    }
                    else if (localName == "Part")
                    {
                        string partName = Attr(el, "Name") ?? "UnknownPart";
                        string version = Attr(el, "Version");
                        var partObj = new Dictionary<string, object>
                        {
                            { "UId", uid },
                            { "Kind", "Part" },
                            { "Name", partName }
                        };
                        if (!string.IsNullOrEmpty(version)) partObj["Version"] = version;

                        // Template values (e.g., SrcType=Int, DestType=Real, Card=3)
                        var templates = new Dictionary<string, string>();
                        foreach (var tv in Children(el, "TemplateValue"))
                        {
                            string tName = Attr(tv, "Name") ?? "Template";
                            templates[tName] = tv.Value?.Trim() ?? "";
                        }
                        if (templates.Count > 0) partObj["Templates"] = templates;

                        // Instance (e.g. IEC_Timer / TON / TOF / CTU embedded in Part)
                        var inst = Child(el, "Instance");
                        if (inst != null)
                        {
                            partObj["Instance"] = FormatInstance(inst);
                        }

                        // Negated pins
                        var negated = Children(el, "Negated")
                            .Select(n => Attr(n, "Name"))
                            .Where(n => !string.IsNullOrEmpty(n))
                            .ToList();
                        if (negated.Count > 0) partObj["NegatedPins"] = negated;

                        // Equation (CALCULATE box math formula!)
                        var eqEl = Child(el, "Equation");
                        if (eqEl != null && !string.IsNullOrWhiteSpace(eqEl.Value))
                        {
                            string eq = eqEl.Value.Trim();
                            partObj["Equation"] = eq;
                            equations.Add(new Dictionary<string, object>
                            {
                                { "UId", uid },
                                { "Part", partName },
                                { "Equation", eq }
                            });
                        }

                        partObj["Pins"] = new Dictionary<string, object>();
                        if (!string.IsNullOrEmpty(uid))
                        {
                            partNodes[uid] = partObj;
                            partLabels[uid] = $"{partName}#{uid}";
                        }
                        orderedParts.Add(partObj);
                    }
                    else if (localName == "Call")
                    {
                        var callInfo = Child(el, "CallInfo");
                        string callName = callInfo != null ? (Attr(callInfo, "Name") ?? "UnknownCall") : "UnknownCall";
                        string blockType = callInfo != null ? Attr(callInfo, "BlockType") : null;

                        var callObj = new Dictionary<string, object>
                        {
                            { "UId", uid },
                            { "Kind", "Call" },
                            { "Name", callName }
                        };
                        if (!string.IsNullOrEmpty(blockType)) callObj["BlockType"] = blockType;

                        var inst = callInfo != null ? Child(callInfo, "Instance") : null;
                        if (inst != null)
                        {
                            callObj["Instance"] = FormatInstance(inst);
                        }

                        callObj["Pins"] = new Dictionary<string, object>();
                        if (!string.IsNullOrEmpty(uid))
                        {
                            partNodes[uid] = callObj;
                            partLabels[uid] = $"{callName}#{uid}";
                        }
                        orderedParts.Add(callObj);
                    }
                }
            }

            // Resolve wires to attach operands/connections directly to each Part/Call pin
            if (wiresEl != null)
            {
                foreach (var wire in Children(wiresEl, "Wire"))
                {
                    var endpoints = wire.Elements().ToList();
                    if (endpoints.Count == 0) continue;

                    // Collect human-readable labels for every endpoint in this wire
                    var endpointDescriptions = new List<Tuple<XElement, string>>();
                    foreach (var ep in endpoints)
                    {
                        string epKind = ep.Name.LocalName;
                        if (epKind == "Powerrail")
                        {
                            endpointDescriptions.Add(Tuple.Create(ep, "POWERRAIL"));
                        }
                        else if (epKind == "OpenCon")
                        {
                            endpointDescriptions.Add(Tuple.Create(ep, "OPEN"));
                        }
                        else if (epKind == "IdentCon")
                        {
                            string refUid = Attr(ep, "UId") ?? "";
                            string val = accessesByUid.TryGetValue(refUid, out var resolved)
                                ? resolved
                                : $"Access#{refUid}";
                            endpointDescriptions.Add(Tuple.Create(ep, val));
                        }
                        else if (epKind == "NameCon")
                        {
                            string refUid = Attr(ep, "UId") ?? "";
                            string pin = Attr(ep, "Name") ?? "";
                            string label = partLabels.TryGetValue(refUid, out var pLabel)
                                ? $"{pLabel}.{pin}"
                                : $"#{refUid}.{pin}";
                            endpointDescriptions.Add(Tuple.Create(ep, label));
                        }
                    }

                    // For each NameCon in the wire, attach all OTHER endpoints on that wire to its Pins dictionary
                    foreach (var epPair in endpointDescriptions)
                    {
                        var ep = epPair.Item1;
                        if (ep.Name.LocalName != "NameCon") continue;

                        string targetUid = Attr(ep, "UId") ?? "";
                        string pinName = Attr(ep, "Name") ?? "";
                        if (!partNodes.TryGetValue(targetUid, out var partObj)) continue;

                        var pins = (Dictionary<string, object>)partObj["Pins"];
                        var connectedValues = endpointDescriptions
                            .Where(other => !ReferenceEquals(other.Item1, ep))
                            .Select(other => other.Item2)
                            .Distinct()
                            .ToList();

                        if (connectedValues.Count == 0) continue;

                        string newVal = connectedValues.Count == 1
                            ? connectedValues[0]
                            : string.Join(", ", connectedValues);

                        if (pins.TryGetValue(pinName, out var existing))
                        {
                            if (existing is List<string> list)
                            {
                                list.Add(newVal);
                            }
                            else
                            {
                                pins[pinName] = new List<string> { existing.ToString(), newVal };
                            }
                        }
                        else
                        {
                            pins[pinName] = newVal;
                        }
                    }
                }
            }

            // Clean up empty Pins dictionaries
            foreach (var p in orderedParts)
            {
                if (p.TryGetValue("Pins", out var pinsObj) && pinsObj is Dictionary<string, object> pinsDict && pinsDict.Count == 0)
                {
                    p.Remove("Pins");
                }
            }

            if (orderedParts.Count > 0) net["Elements"] = orderedParts;
            if (equations.Count > 0) net["Equations"] = equations;
            if (constants.Count > 0) net["Constants"] = constants;
        }

        private static string FormatAccess(XElement accessEl, out string constType, out string constValue)
        {
            constType = null;
            constValue = null;
            string scope = Attr(accessEl, "Scope") ?? "";

            if (scope == "LiteralConstant" || scope == "TypedConstant")
            {
                var constantEl = Child(accessEl, "Constant");
                if (constantEl != null)
                {
                    constType = Child(constantEl, "ConstantType")?.Value?.Trim();
                    constValue = Child(constantEl, "ConstantValue")?.Value?.Trim() ?? constantEl.Value?.Trim();
                    if (!string.IsNullOrEmpty(constType) && scope == "TypedConstant" && constValue != null && !constValue.Contains("#"))
                    {
                        return $"{constType}#{constValue}";
                    }
                    if (!string.IsNullOrEmpty(constType))
                    {
                        return $"{constValue} ({constType})";
                    }
                    return constValue ?? "";
                }
            }

            if (scope == "LocalConstant" || scope == "GlobalConstant")
            {
                var constantEl = Child(accessEl, "Constant");
                string cName = constantEl != null ? Attr(constantEl, "Name") : null;
                if (!string.IsNullOrEmpty(cName))
                {
                    return scope == "LocalConstant" ? $"#{cName}" : $"\"{cName}\"";
                }
            }

            if (scope == "Address")
            {
                var addr = Child(accessEl, "Address");
                if (addr != null)
                {
                    string area = Attr(addr, "Area") ?? "";
                    string type = Attr(addr, "Type") ?? "";
                    string bitOffset = Attr(addr, "BitOffset") ?? "";
                    string blockNum = Attr(addr, "BlockNumber");
                    if (int.TryParse(bitOffset, out int bits))
                    {
                        int byteAddr = bits / 8;
                        int bitAddr = bits % 8;
                        string areaPrefix = MapAddressArea(area);
                        string typePrefix = MapAddressSize(type);
                        if (!string.IsNullOrEmpty(blockNum))
                        {
                            return $"%DB{blockNum}.DB{typePrefix}{byteAddr}" + (type == "Bool" ? $".{bitAddr}" : "");
                        }
                        return type == "Bool"
                            ? $"%{areaPrefix}{byteAddr}.{bitAddr}"
                            : $"%{areaPrefix}{typePrefix}{byteAddr}";
                    }
                    return $"%{area}:{type}@{bitOffset}";
                }
            }

            if (scope == "PredefinedVariable")
            {
                var pv = Child(accessEl, "PredefinedVariable");
                string pvName = pv != null ? Attr(pv, "Name") : null;
                if (!string.IsNullOrEmpty(pvName)) return pvName;
            }

            var symbolEl = Child(accessEl, "Symbol");
            if (symbolEl != null)
            {
                string sym = FormatSymbol(symbolEl, scope == "LocalVariable");
                var addrEl = Child(accessEl, "Address");
                if (addrEl != null)
                {
                    return sym;
                }
                return sym;
            }

            return accessEl.Value?.Trim() ?? scope;
        }

        private static string FormatSymbol(XElement symbolEl, bool isLocal)
        {
            var sb = new StringBuilder();
            if (isLocal) sb.Append("#");

            bool first = true;
            foreach (var child in symbolEl.Elements())
            {
                string ln = child.Name.LocalName;
                if (ln == "Component")
                {
                    string name = Attr(child, "Name") ?? "";
                    if (!first) sb.Append(".");
                    if (first && !isLocal)
                    {
                        sb.Append($"\"{name}\"");
                    }
                    else
                    {
                        sb.Append(name);
                    }

                    // Check for array subscripts inside Component (e.g. <Access .../> children)
                    var indexAccesses = Children(child, "Access").ToList();
                    if (indexAccesses.Count > 0)
                    {
                        sb.Append("[");
                        sb.Append(string.Join(", ", indexAccesses.Select(a => FormatAccessForCode(a))));
                        sb.Append("]");
                    }
                    first = false;
                }
                else if (ln == "Token")
                {
                    // Skip separator tokens if we already formatted dot/brackets, or keep slice tokens
                    string t = Attr(child, "Text");
                    if (t != "." && t != "[" && t != "]" && t != "," && !string.IsNullOrEmpty(t))
                    {
                        sb.Append(t);
                    }
                }
            }

            return sb.ToString();
        }

        private static string FormatInstance(XElement instanceEl)
        {
            string scope = Attr(instanceEl, "Scope") ?? "";
            bool isLocal = scope == "LocalVariable";
            var comps = Children(instanceEl, "Component").ToList();
            if (comps.Count > 0)
            {
                var names = comps.Select(c => Attr(c, "Name") ?? "").ToList();
                if (isLocal) return "#" + string.Join(".", names);
                if (names.Count == 1) return $"\"{names[0]}\"";
                return $"\"{names[0]}\"." + string.Join(".", names.Skip(1));
            }
            return instanceEl.Value?.Trim() ?? "";
        }

        private static string ReconstructStructuredText(XElement stEl)
        {
            var sb = new StringBuilder();
            AppendStructuredTextNodes(stEl, sb);
            return sb.ToString().TrimEnd();
        }

        private static void AppendStructuredTextNodes(XElement parent, StringBuilder sb)
        {
            foreach (var node in parent.Elements())
            {
                AppendSingleStructuredTextNode(node, sb);
            }
        }

        private static void AppendStructuredTextCall(XElement callEl, StringBuilder sb)
        {
            var callInfo = Child(callEl, "CallInfo");
            var instruction = Child(callEl, "Instruction");

            if (callInfo != null)
            {
                AppendCallInfoOrInstruction(callInfo, sb, isInstruction: false);
            }
            else if (instruction != null)
            {
                AppendCallInfoOrInstruction(instruction, sb, isInstruction: true);
            }

            // Emit any sibling children outside CallInfo/Instruction (older/variant schemas)
            foreach (var child in callEl.Elements())
            {
                string ln = child.Name.LocalName;
                if (ln == "CallInfo" || ln == "Instruction") continue;
                AppendSingleStructuredTextNode(child, sb);
            }
        }

        private static void AppendCallInfoOrInstruction(XElement el, StringBuilder sb, bool isInstruction)
        {
            var inst = Child(el, "Instance");
            if (inst != null)
            {
                sb.Append(FormatInstance(inst));
            }
            else
            {
                string name = Attr(el, "Name") ?? "";
                if (!string.IsNullOrEmpty(name))
                {
                    sb.Append(isInstruction ? name : $"\"{name}\"");
                }
            }

            foreach (var child in el.Elements())
            {
                string ln = child.Name.LocalName;
                if (ln == "Instance" || ln == "TemplateValue") continue;
                AppendSingleStructuredTextNode(child, sb);
            }
        }

        private static void AppendParameter(XElement paramEl, StringBuilder sb)
        {
            string paramName = Attr(paramEl, "Name");
            bool hasNameToken = paramEl.Elements().Any(e => e.Name.LocalName == "Token" && Attr(e, "Text") == paramName);
            if (!string.IsNullOrEmpty(paramName) && !hasNameToken)
            {
                sb.Append(paramName);
            }
            AppendStructuredTextNodes(paramEl, sb);
        }

        private static void AppendSingleStructuredTextNode(XElement node, StringBuilder sb)
        {
            // Wrap in temporary container? Better: dispatch directly without reparenting the XElement.
            string ln = node.Name.LocalName;
            switch (ln)
            {
                case "Blank":
                    int spaces = 1;
                    if (int.TryParse(Attr(node, "Num"), out int s) && s > 0) spaces = s;
                    sb.Append(' ', spaces);
                    break;
                case "NewLine":
                    int lines = 1;
                    if (int.TryParse(Attr(node, "Num"), out int l) && l > 0) lines = l;
                    for (int i = 0; i < lines; i++) sb.Append('\n');
                    break;
                case "Token":
                    sb.Append(Attr(node, "Text") ?? "");
                    break;
                case "LineComment":
                    sb.Append("//");
                    sb.Append(Child(node, "Text")?.Value ?? node.Value);
                    break;
                case "Comment":
                    sb.Append("(*");
                    sb.Append(Child(node, "Text")?.Value ?? node.Value);
                    sb.Append("*)");
                    break;
                case "Access":
                    sb.Append(FormatAccessForCode(node));
                    break;
                case "Parameter":
                    AppendParameter(node, sb);
                    break;
                case "NamelessParameter":
                    AppendStructuredTextNodes(node, sb);
                    break;
                case "Call":
                    AppendStructuredTextCall(node, sb);
                    break;
                case "CallInfo":
                    AppendCallInfoOrInstruction(node, sb, isInstruction: false);
                    break;
                case "Instruction":
                    AppendCallInfoOrInstruction(node, sb, isInstruction: true);
                    break;
                case "TemplateValue":
                    break;
                case "Text":
                    sb.Append(node.Value);
                    break;
                default:
                    if (node.HasElements) AppendStructuredTextNodes(node, sb);
                    else
                    {
                        string txt = Attr(node, "Text") ?? node.Value;
                        if (!string.IsNullOrEmpty(txt)) sb.Append(txt);
                    }
                    break;
            }
        }

        private static string FormatAccessForCode(XElement accessEl)
        {
            string scope = Attr(accessEl, "Scope") ?? "";

            if (scope == "Call")
            {
                var sb = new StringBuilder();
                AppendStructuredTextCall(accessEl, sb);
                return sb.ToString();
            }

            if (scope == "LiteralConstant" || scope == "TypedConstant")
            {
                var constantEl = Child(accessEl, "Constant");
                if (constantEl != null)
                {
                    string val = Child(constantEl, "ConstantValue")?.Value?.Trim() ?? constantEl.Value?.Trim() ?? "";
                    string type = Child(constantEl, "ConstantType")?.Value?.Trim();
                    if (scope == "TypedConstant" && !string.IsNullOrEmpty(type) && !val.Contains("#"))
                    {
                        return $"{type}#{val}";
                    }
                    return val;
                }
            }

            return FormatAccess(accessEl, out _, out _);
        }

        private static string ReconstructStatementList(XElement stlEl)
        {
            var lines = new List<string>();
            foreach (var stmt in Children(stlEl, "StlStatement"))
            {
                var sb = new StringBuilder();
                var token = Child(stmt, "StlToken");
                if (token != null)
                {
                    sb.Append(Attr(token, "Text") ?? "");
                }

                var access = Child(stmt, "Access");
                if (access != null)
                {
                    if (sb.Length > 0) sb.Append(" ");
                    sb.Append(FormatAccessForCode(access));
                }

                var comment = Child(stmt, "LineComment");
                if (comment != null)
                {
                    if (sb.Length > 0) sb.Append(" ");
                    sb.Append("//");
                    sb.Append(Child(comment, "Text")?.Value ?? comment.Value);
                }

                if (sb.Length > 0) lines.Add(sb.ToString().TrimEnd());
            }
            return string.Join("\n", lines);
        }

        private static string ExtractMultilingualText(XElement objList, string compositionName)
        {
            foreach (var mlt in Children(objList, "MultilingualText"))
            {
                if (!string.Equals(Attr(mlt, "CompositionName"), compositionName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var innerObjList = Child(mlt, "ObjectList");
                if (innerObjList == null) continue;

                foreach (var item in Children(innerObjList, "MultilingualTextItem"))
                {
                    var attr = Child(item, "AttributeList");
                    string text = attr != null ? Child(attr, "Text")?.Value?.Trim() : null;
                    if (!string.IsNullOrEmpty(text)) return text;
                }
            }
            return "";
        }

        private static string MapAddressArea(string area)
        {
            switch (area)
            {
                case "Input": return "I";
                case "Output": return "Q";
                case "Memory": return "M";
                case "PeripheryInput": return "I";
                case "PeripheryOutput": return "Q";
                case "DB": return "DB";
                default: return area;
            }
        }

        private static string MapAddressSize(string type)
        {
            switch (type)
            {
                case "Bool": return "X";
                case "Byte": return "B";
                case "Word":
                case "Int":
                case "UInt": return "W";
                case "DWord":
                case "DInt":
                case "UDInt":
                case "Real": return "D";
                default: return "";
            }
        }

        private static XElement Child(XElement parent, string localName)
        {
            return parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
        }

        private static IEnumerable<XElement> Children(XElement parent, string localName)
        {
            if (parent == null) return Enumerable.Empty<XElement>();
            return parent.Elements().Where(e => e.Name.LocalName == localName);
        }

        private static string Attr(XElement el, string name)
        {
            return el?.Attribute(name)?.Value;
        }

        private static void AddIfPresent(Dictionary<string, object> dict, string key, string value)
        {
            if (!string.IsNullOrEmpty(value)) dict[key] = value;
        }

        private static void AddChildTextIfPresent(Dictionary<string, object> dict, XElement parent, string childName)
        {
            string val = Child(parent, childName)?.Value?.Trim();
            if (!string.IsNullOrEmpty(val)) dict[childName] = val;
        }
    }
}
