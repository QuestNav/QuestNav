# NAPA native libraries

QuestNav's optional NAPA tag detector uses the prebuilt native library from the published
**napa-vision==1.1.0** PyPI wheels, committed through Git LFS under `unity/Assets/Plugins/napa`.
The detector source is not vendored or built here. The C# P/Invoke wrapper in
`unity/Assets/QuestNav/Native/Napa` calls the library directly; Python is not needed to build or
run QuestNav.

| File | Taken from | SHA-256 |
| --- | --- | --- |
| `Android/arm64-v8a/libnapa.so` | `napa_vision-1.1.0-py3-none-android_24_arm64_v8a.whl`: `napa_vision/_native/_napa_core.cpython-313-aarch64-linux-android.so` | `7f8522d682ef1a5920cdaccd0192b305aae03cd35c45a613836432cea5075dbc` |
| `Windows/x64/napa.dll` | `napa_vision-1.1.0-py3-none-win_amd64.whl`: `napa_vision/_native/_napa_core.cp311-win_amd64.pyd` | `96e751c7a08bf678769e830f7c88e5b76d1af235857e8a02f51c4ffdcb88a4b2` |
| `Windows/x64/vcruntime140-052ad6a20d375957e82aa6a3c441ea54.dll` | `napa_vision-1.1.0-py3-none-win_amd64.whl`: `napa_vision.libs/vcruntime140-052ad6a20d375957e82aa6a3c441ea54.dll` | `052ad6a20d375957e82aa6a3c441ea548d89be0981516ca7eb306e063d5027f4` |

The Android library only links `libc`, `libm` and `libdl`. The Windows `.pyd` is a DLL with the same
C exports, used by the Unity Editor, with the wheel's bundled VC runtime beside it.

## License

NAPA is not MIT licensed. It is available under GPL-3.0-only, commercially, or, for QuestNav, under
the NAPA QuestNav Integration License. The 1.1.0 wheel's `LICENSE`, `NOTICE` and
`THIRD_PARTY_NOTICES` and the integration license are committed as
`unity/Assets/StreamingAssets/napa-*.txt` and ship in the app. Update them with the version.

## Conventions

`napa_detect_options` returns corners in OpenCV order with pixel (0, 0)'s center at (0, 0). `NapaCore`
converts them to libapriltag's conventions, which PoseLib and `AprilTagFieldLayout.GetTagCorners`
expect:

- libapriltag corner `i` is NAPA corner `{1, 0, 3, 2}[i]`, because NAPA starts at the official
  artwork's bottom-right corner and libapriltag at its bottom-left (NAPA's `docs/api.md`);
- add 0.5 px to x and y.

## Updating

Pick a published version that has both wheels, extract the three files above from them, and
update the table. Replace the license files from the new wheel. If a bundled DLL's name changes,
update its `.meta` file too. Compare `napa_core.h` between the two release tags and mirror any
`napa_params` or `napa_detection` change in `NapaNatives.cs` and the layout pins in
`NativeStructLayoutTests`. `NapaCore` checks `napa_params_size()`, and QuestNav falls back to
libapriltag on a mismatch instead of passing a struct of the wrong size.

Release: https://pypi.org/project/napa-vision/1.1.0/
