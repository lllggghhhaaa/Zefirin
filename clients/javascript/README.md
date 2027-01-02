# zefirin

The files of a Zefirin project from Node.js 20 or later, Deno and Bun. No dependencies.

```js
import { openAsBlob } from 'node:fs';
import { ZefirinProject } from 'zefirin';

const shop = new ZefirinProject({ url: 'https://files.example.com', project: 'my-shop', key: apiKey });

await shop.put('notes/hello.txt', 'Hello', { contentType: 'text/plain' });
await shop.putLarge('videos/video.mp4', await openAsBlob('video.mp4')); // In parts, over several connections.

for await (const file of shop.list('notes/')) console.log(file.path, file.length);
for await (const file of shop.search('hello')) console.log(file.path); // Anywhere in the path.

for (const day of await shop.usageDays(30)) console.log(day.day, day.bytesSent);
```

- Keep keys out of browsers: let your server call `sign()`, and upload to the address it returns.
- Temporary failures are tried again. What the server refuses is a `ZefirinError` with its status and code.
- `batch()` does up to 1,000 small operations in one request.
- `deleteFolder()`, `copyFolder()` and `moveFolder()` do it for a whole folder. With `dryRun: true`, they only count the files.
- `put()` doesn't send content of 1 MB or more that the project has already. For `putLarge()`, pass `sha256` if you know it.
- `sign()` works for what the key itself may do, for up to an hour. Longer needs the scope `Admin`.
- `sign()` with `ifNew: true` makes an address that can't replace a file, for example one that you have checked already.
- `project()` tells how many files the project has and their size, without listing them.
- `get()` with `version: '720p'` gives a smaller version of a video, and `videos(path)` lists what there is.
- `config()` and `setConfig()` read and apply the project's settings as one document.
- `isWebhookValid()` checks that a webhook's message comes from the server.
