# EchoWave desktop client

C# / .NET 10 / WPF client of the EchoWave API. It calls only the API (`ApiClient.cs`), with a JWT from sign-in.

## Run

Start PostgreSQL, the inference service and the API first (repository README, "How to run"), then:

```powershell
dotnet run --project backend/src/EchoWave.Desktop
```

The client uses `http://localhost:5278/api/`; set `ECHOWAVE_API_URL` to use another API.

## Accounts

| Username | Role | Landing screen |
|---|---|---|
| `manager` | Manager | Datasets & tasks |
| `annotator` | Annotator | My tasks |

Passwords are the API's user secrets `Seed:Passwords:Manager` and `:Annotator`. Two roles (DECISIONS 37): the Annotator
also checks the flagged frames of their own loops; the Manager approves or returns loops and exports.

[`FRONTEND_WORKFLOW.md`](FRONTEND_WORKFLOW.md) explains what each screen and button does; [`API_INTEGRATION.md`](API_INTEGRATION.md)
maps the screens to API calls.
