# Zefirin.Client

The files of a Zefirin project from .NET.

```csharp
using Zefirin.Client;

var http = new HttpClient { BaseAddress = new Uri("https://files.example.com") };
var shop = new ZefirinProject(http, "my-shop", apiKey);

await shop.PutAsync("notes/hello.txt", "Hello"u8.ToArray(), "text/plain");
await using (var video = File.OpenRead("video.mp4"))
    await shop.PutLargeAsync("videos/video.mp4", video, "video/mp4"); // In parts, over several connections.

await foreach (var file in shop.ListAsync("notes/")) Console.WriteLine($"{file.Path}: {file.Length}");
await foreach (var file in shop.SearchAsync("hello")) Console.WriteLine(file.Path); // Anywhere in the path.

foreach (var day in await shop.UsageDaysAsync(30)) Console.WriteLine($"{day.Day}: {day.BytesSent} bytes sent");
```

In an app with dependency injection, this adds one `ZefirinProject` for all of it:

```csharp
builder.Services.AddZefirin(options => builder.Configuration.GetSection("Zefirin").Bind(options));
```
```json
{
  "Zefirin": {
    "Url": "http://zefirin:8080",
    "PublicUrl": "https://files.example.com",
    "Project": "my-shop",
    "Key": "<API key, scope Write>",
    "SigningKeyId": "<ID>",
    "SigningKeySecret": "<secret>"
  }
}
```

`SignAsync` makes addresses that work without a key. The server signs what the API key itself may do, for up to an hour. With a signing key, they are signed in the app, for as long as you like:

```csharp
var upload = await shop.SignAsync(new SignRequest("PUT", "inbox/cat.png", ExpiresIn: 600, MaxLength: 5_000_000, ContentType: "image/png", IfNew: true));
```

- `IfNew` makes sure that the address can't replace a file, for example one that you have checked already.
- Only the first `SignAsync` sends a request, for the project's ID. Set `ProjectId` to avoid that too; a key that is limited to a prefix needs it.
- Keep the clock of the app's computer right: the addresses expire by it.
- Temporary failures are tried again. What the server refuses is a `ZefirinException` with its status and code.
- `BatchAsync` does up to 1,000 small operations in one request.
- `DeleteFolderAsync`, `CopyFolderAsync` and `MoveFolderAsync` do it for a whole folder. With `dryRun`, they only count the files.
- `PutAsync` doesn't send content of 1 MB or more that the project has already. For `PutLargeAsync`, pass `sha256` if you know it.
- `ProjectAsync` tells how many files the project has and their size, without listing them.
- `OpenAsync` with `version: "720p"` gives a smaller version of a video, and `VideoAsync` lists what there is.
- `ConfigAsync` and `SetConfigAsync` read and apply the project's settings as one document.
- `IsWebhookValid` checks that a webhook's message comes from the server.
