# Contributing to Sidekick

Branch from `main`, make a focused change and open a pull request. Include a short description of what changed, how you verified it and any behavior that needs a live desktop test.

Run these checks with the .NET 10 SDK on Windows.

```powershell
dotnet test Sidekick.slnx -c Release
./scripts/package.ps1
```

The Windows build and tests check runs for pull requests and pushes to main. It builds both processes, runs tests and verifies packaging. CI uses no live T3 credentials, game, administrator helper or interactive desktop.

Keep local thread IDs, links, screenshots of private workspaces, access tokens and build outputs out of commits. Use fictional thread data in tests. The optional input helper must stay separate from T3 access. Changes to overlay behavior should include a manual focus check and explain what was tested on Windows.

Contributions are licensed under the [MIT license](LICENSE).
