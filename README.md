# PayFlow

A local payment sandbox built with ASP.NET Core 10 and vanilla JavaScript. Explore what happens when a checkout request reaches the server twice.

## Run locally

With the .NET 10 SDK installed, run the following from the repository root.

```sh
dotnet run --urls http://localhost:5080
```

Open [localhost:5080](http://localhost:5080). Simulate a **$49 payment**, then click **Replay request**. The total stays at $49. Refund the payment and replay it again. The total stays at $0.

## API behavior

| Request | Result |
| --- | --- |
| POST /payments | Send a UUID in `key` and 1–1,000,000 integer USD `cents`. Returns 201. |
| POST /payments with the same key | 200 with current state for the same amount, 409 for a different amount |
| POST /payments/{key}/refund | Full refund, safe to repeat |
| GET /payments | Newest payments first |
| GET /payments/{key} | Single payment or 404 |

A single lock keeps lookup and insertion atomic within one process. Each new form submission creates a fresh key. Replay explicitly reuses the original key.

This demo has no authentication or real payment provider. All visitors share in-memory data that resets on restart. Keep it on localhost and use fictional amounts only.

Run `./smoke.ps1` in PowerShell 7 against a running local instance to verify the API.
