using System.Text.Json.Nodes;
using TheoriaCast.Studio;

const string example = """
{
  "roles":[{"id":"lead","aliases":["Red Studio"],"positionX":-0.5},{"id":"guest","aliases":["Blue Studio"]},{"id":"third"}],
  "variants":[{"id":"casual","aliases":["Every Day"]}],"defaultVariant":"casual",
  "items":[{"id":"item-1","aliases":["North"]}],"assignments":[{"id":"announcer","aliases":["Paper bird"],"task":"explain"}],
  "presentationFields":{"oldLead":"firstModelId","oldGuest":"secondModelId"}
}
""";
var profile = ProductProfile.FromJson(example);
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
void Reject(Action operation)
{
    try { operation(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Ambiguous input was accepted.");
}
Check(profile.Roles.SequenceEqual(["lead", "guest", "third"]), "Role order changed.");
Check(profile.RoleOf(@"folder\Red_Studio_v023.vrm") == "lead" &&
      profile.RoleOf("BlueStudio") == "guest" && profile.RoleOf("breadStudio") == "",
      "Token boundaries or export aliases changed.");
Check(profile.RoleOf("red studio/other.vrm") == "" && profile.PositionOf("lead") == -0.5f,
    "A directory component became a role or the configured position changed.");
Reject(() => profile.RoleOf("lead-guest.vrm"));
Check(profile.VariantOf("every-day") == profile.DefaultVariant, "Variant alias failed.");
Check(profile.ItemOf("north") == "item-1" && profile.ItemOf("unlisted") == "", "Item resolution failed.");
Check(profile.TaskOf("paper_bird") == "explain" && profile.TaskOf("unknown") == "general", "Task fallback failed.");
var old = JsonNode.Parse("""{"oldLead":"model-3","oldGuest":"model-7","take":{"id":"same"}}""")!.AsObject();
var upgraded = profile.ImportPresentation(old);
Check(upgraded["firstModelId"]!.GetValue<string>() == "model-3" &&
      upgraded["secondModelId"]!.GetValue<string>() == "model-7" &&
      upgraded["take"]!["id"]!.GetValue<string>() == "same" && !upgraded.ContainsKey("oldLead") &&
      old.ContainsKey("oldLead"), "The import lost a model or mutated the source.");
Check(JsonNode.DeepEquals(upgraded, profile.ImportPresentation(upgraded)), "Import was not idempotent.");
Reject(() => profile.ImportPresentation(JsonNode.Parse("""{"oldLead":"a","firstModelId":"b"}""")!.AsObject()));
var empty = ProductProfile.FromJson("""{"roles":[],"variants":[],"items":[],"assignments":[],"defaultVariant":""}""");
Check(empty.Roles.Count == 0 && empty.Items.Count == 0 && empty.RoleOf("lead") == "", "Empty profile inherited roles.");
Reject(() => ProductProfile.FromJson(example.Replace("Blue Studio", "Red Studio")));
Reject(() => ProductProfile.FromJson(example.Replace("oldGuest", "firstModelId")));
Reject(() => ProductProfile.FromJson(example.Replace("Red Studio", "-_ ")));
Reject(() => empty.PositionOf(""));
Reject(() => profile.RoleLabel("unregistered"));
Console.WriteLine("PASS product profiles, legacy imports, empty and ambiguous inputs");
