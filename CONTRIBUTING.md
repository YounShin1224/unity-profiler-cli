# Contributing to unity-profiler-cli

## Engineering Constraints
1. **Strict C# 8.0 subset**: all code under `upm/Editor/` and `upm/Tests/` must compile cleanly with zero warnings across Unity `2020.3 LTS` through `Unity 6.6`. Do not use C# 9+ syntax (`record`, target-typed `new()`, `init`, `is not`, file-scoped namespaces).
2. **Minimal dependencies**:
   - UPM package dependencies are strictly limited to `com.unity.nuget.newtonsoft-json` and `com.unity.ugui`.
   - CLI (`upm/Tools~/cli/`) must remain strictly zero-dependency Node 18+ ESM using built-in modules only.
3. **Unity `.meta` hygiene**: every folder, `.cs`, and `.asmdef` under `upm/` (outside `Tools~/`, `Skills~/`, `Samples~/`) requires a matching `.meta` with a unique 32-hex GUID. Never commit `.meta` files inside tilde (`~`) folders.
4. **Skill parity**: keep `skills/unity-profiler-cli/SKILL.md` and `upm/Skills~/unity-profiler-cli/SKILL.md` byte-identical.
5. **Runtime isolation**: all temporary/persisted state belongs exclusively under `Library/UnityProfilerCli/`, never `Assets/`.

## Local Verification
```bash
npm test
npm run verify
```

To run Unity EditMode & PlayMode tests against a host Unity project mounting `upm/`:
```bash
"<Unity.exe>" -batchmode -projectPath "<HostProject>" -runTests -testPlatform EditMode -testResults "results.xml" -logFile "editor_test.log"
```
Confirm zero compile errors/warnings in `editor_test.log` and 100% pass rate in `results.xml`.
