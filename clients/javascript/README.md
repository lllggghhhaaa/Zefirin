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
- `sign()` with `ifNew: true` makes an address that can't replace a file, for example one that you have checked already.
- `project()` tells how many files the project has and their size, without listing them.
- `config()` and `setConfig()` read and apply the project's settings as one document.
- `isWebhookValid()` checks that a webhook's message comes from the server.
