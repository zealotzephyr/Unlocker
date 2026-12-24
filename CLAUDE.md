# Unlocker

Windows desktop tool (C#) that unlocks and deletes files that are in use. Reply in Thai.

- `src/Core.cs`: logic. `src/App.cs`: user interface.
- Build: `powershell -ExecutionPolicy Bypass -File build.ps1`. There is no test suite, so at least check that it builds.
- It uses the C# compiler that ships with Windows, so keep to C# 5 syntax.

## Git

When a task is finished and the build succeeds, commit with a clear message and push to `origin`.
Do not push unfinished or broken work. Never commit secrets or `.exe` files, and never force-push.
