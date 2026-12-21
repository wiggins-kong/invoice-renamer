using Invoices;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var cases = new[]
{
    ("样例1", "25512345678901234567|2026年08月15日|深圳市某某科技有限公司|北京某某商贸有限公司|||100.00|壹佰元整|电子普通发票|91440300MA5XXXXXXX|91110108MA01XXXXXX"),
    ("样例2", "25512345678901234568|2026年08月12日|广州某某软件有限公司|上海某某供应链有限公司|||5000.00|伍仟元整|电子专用发票|91440100MA5XXXXXXX|91310000MA1XXXXXXX"),
    ("26447000002000000001", "26447000002000000001|2026年08月13日|广州云帆贸易有限公司|广州明辉制药有限公司|293.81|38.19|332.00|叁佰叁拾贰圆整|电子专用发票|91440100MA5FAKE001|91440100MA5FAKE002"),
    ("26447000002000000002", "26447000002000000002|2026年08月12日|广州云帆贸易有限公司||455.20|59.18|514.38|伍佰壹拾肆元叁角捌分|电子专用发票||"),
    ("水印", "26453579152834615209|2026年08月08日|广州云帆贸易有限公司|广州明辉制药有限公司|106.64|13.86|120.50|壹佰贰拾元伍角整|电子专用发票||")
};
foreach (var (prefix, expected) in cases)
{
    var path = Directory.GetFiles(prefix.StartsWith("样例") ? "samples" : "tests/fixtures", prefix + "*.pdf").Single();
    var (fields, text) = Invoice.Read(path);
    var actual = string.Join('|', fields.Values);
    Check(expected == actual, $"{prefix}: {actual}\n{text}");
    Console.WriteLine($"PASS {prefix} {fields["amount"]}");
}
Console.WriteLine("PDF 5/5");

var temp = Directory.CreateTempSubdirectory("invoices-");
try
{
    string FileAt(string file) => Path.Combine(temp.FullName, file);
    var src = FileAt("A.pdf");
    var other = FileAt("B.pdf");
    var taken = FileAt("C.pdf");
    File.WriteAllText(src, "first");
    File.WriteAllText(other, "second");
    File.WriteAllText(taken, "existing");
    var service = new Renamer(temp.FullName);
    Check(service.Apply([(src, "C")], true).Single().Target == null, "skip");
    var moved = service.Apply([(src, "C"), (other, "C")], false);
    Check(moved[0].Target == FileAt("C_1.pdf") && moved[1].Target == FileAt("C_2.pdf") && File.ReadAllText(taken) == "existing", "suffix");
    File.WriteAllText(src, "collision");
    Check(service.Undo().Count(r => r.Target != null) == 1 && File.ReadAllText(src) == "collision" && File.ReadAllText(other) == "second", "partial undo");
    File.Delete(src);
    Check(service.Undo().Single().Target == src && File.ReadAllText(src) == "first", "undo retry");
    Check(service.Undo().Count == 0, "empty undo");
    File.Move(src, FileAt("legacy.pdf"));
    var undo = FileAt("undo_log.json");
    File.WriteAllText(undo, System.Text.Json.JsonSerializer.Serialize(new[] { new { ts = "2026-08-15T12:00:00", items = new[] { new { old = src, @new = FileAt("legacy.pdf") } } } }));
    Check(service.Undo().Single().Target == src && File.ReadAllText(src) == "first", "existing Electron undo format");
    File.WriteAllText(undo, "broken history");
    try { service.Apply([(src, "new")], false); throw new Exception("corrupt history accepted"); } catch (System.Text.Json.JsonException) { }
    Check(File.ReadAllText(src) == "first" && File.ReadAllText(undo) == "broken history", "preserve unparseable history");
    Check(new Naming().Render(new() { ["date"] = "2026", ["amount"] = "10/2" }) == "2026_10_2", "template");
    Console.WriteLine("PASS template, skip, suffix, non-overwrite, partial undo + retry, legacy/damaged history");

    var sampleKey = Guid.NewGuid().ToString("N");
    var legacy = FileAt("config.json");
    var legacyJson = $$$"""{"ui":{"theme":"dark"},"extraction":{"mode":"regex"},"llm":{"api_key":"{{{sampleKey}}}","keys":{"custom":"enc:opaque"}},"naming":{"template":[{"t":"field","v":"date"}]}}""";
    File.WriteAllText(legacy, legacyJson);
    var settings = Settings.Load(temp.FullName);
    settings.Save(temp.FullName);
    var saved = File.ReadAllText(FileAt("config.winui.json"));
    Check(!saved.Contains(sampleKey) && !saved.Contains("api_key") && saved.Contains("dpapi:") && saved.Contains("enc:opaque"), "cipher only");
    var loaded = Settings.Load(temp.FullName);
    Check(File.ReadAllText(legacy) == legacyJson && loaded.Llm.GetKey() == sampleKey && loaded.Ui.Theme == "dark" && loaded.Extraction.Mode == "regex" && loaded.Naming.Template.Count == 1, "migration");
    loaded.Llm.Provider = "custom";
    try { loaded.Llm.GetKey(); throw new Exception("legacy cipher accepted"); } catch (InvalidDataException) { }
    loaded.Llm.ChangeKey("custom", "");
    Check(loaded.Llm.GetKey() == "", "clear key");
    Console.WriteLine("PASS DPAPI roundtrip, migration, provider isolation, legacy ciphertext, clear");

    var client = new Llm(new HttpClient(new Stub()));
    Check((await client.Models(settings.Llm)).Single() == "model1", "models");
    var fields = Invoice.Empty();
    fields["seller"] = "local";
    Check(!Llm.Needed("regex", fields) && Llm.Needed("hybrid", fields), "modes");
    int calls = 0;
    var usage = await client.Extract(settings.Llm, "text", fields, false, () => calls++);
    Check(calls == 2 && usage == new Usage(8, 3, 11) && fields["seller"] == "local" && fields["date"] == "2026年08月15日", "hybrid");
    await client.Extract(settings.Llm, "text", fields, true, () => calls++);
    Check(fields["seller"] == "remote", "force");
    Console.WriteLine("PASS mock models, hybrid, forced LLM, retry, usage");
}
finally { temp.Delete(true); }

sealed class Stub : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Headers.Authorization?.Scheme != "Bearer") throw new Exception("auth");
        if (request.RequestUri!.AbsolutePath == "/v1/models")
            return new() { Content = new StringContent("""{"data":[{"id":"model1"}]}""") };
        if (request.RequestUri.AbsolutePath != "/v1/chat/completions") throw new Exception("path");
        if ((await request.Content!.ReadAsStringAsync(token)).Contains("response_format")) return new(System.Net.HttpStatusCode.BadRequest);
        return new() { Content = new StringContent("""{"choices":[{"message":{"content":"```json\n{\"seller\":\"remote\",\"date\":\"2026-8-15\"}\n```"}}],"usage":{"prompt_tokens":8,"completion_tokens":3}}""") };
    }
}
