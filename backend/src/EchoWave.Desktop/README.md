# EchoWave Frontend Prototype

C# / .NET 8 / WPF frontend based on the EchoWave Rev. 2 wireframes.

## Run in VS Code

1. Install the .NET 8 SDK.
2. Install the Microsoft **C# Dev Kit** extension in VS Code.
3. Open this folder.
4. In the terminal run:

```powershell
dotnet restore
dotnet build
dotnet run
```

## Demo accounts

| Username | Role | Landing screen |
|---|---|---|
| `a.karim` | Manager | Datasets & tasks |
| `l.fatima` | Annotator | My tasks |
| `n.more` | Expert Reviewer | My reviews |

The prototype accepts any password.

## Main improvements in this version

- Removed the role selector from Sign In. Role comes from the account.
- Added working frame navigation in the annotation workspace.
- Added anchor add/remove behaviour.
- Added manual anchor annotation state and propagation gate.
- Added working quality-check → submit workflow.
- Added flagged-frame selection.
- Added reviewer correction and accept actions.
- Added review completion tracking.
- Added re-propagation demo flow.
- Added completeness gate before approval.
- Export stays disabled until approval.
- Added back/navigation actions.
- Added `FRONTEND_WORKFLOW.md` explaining what happens after each click.

## Backend

The UI currently uses mock data so it can be demonstrated without the backend. `ApiClient.cs` is the integration point for the existing ASP.NET Core Web API.
