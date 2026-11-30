# WP-104 — Native-Only FFmpeg Pipeline Completion

## Work Package Metadata
- **SRS Ref:** SRS-MED-002
- **Base Ref:** `feature/ffmpeg-nuget`
- **Target Branch:** `feature/ffmpeg-nuget`
- **Assigned federation roles:** `@ProjectLead`, `@SystemArchitect`, `@SoftwareEngineer`, `@AppSec_Engineer`, `@VnV_Engineer`, `@CM_Specialist`
- **Status:** Completed

## Objective
Complete the migration of all media operations to the in-process FFmpeg.AutoGen/native NuGet pipeline. No media operation may resolve, search for, invoke, or reference external FFmpeg/FFprobe executable binaries.

## Scope
1. Remove executable path configuration and resolver APIs from media components.
2. Replace advanced frame extraction, spritesheet generation, waveform fallback, composition, concat/export, dummy-gap generation, and playback transcoding subprocesses with native Core media services.
3. Keep MediaMTX process supervision unchanged; it is not an FFmpeg media operation.
4. Preserve non-locking file access and cancellation propagation.
5. Add ATP tests proving no media subprocess launch/path lookup and native service behavior.
6. Run AppSec dependency/process-spawn audit, V&V tests, build/publish validation, and CM checks.

## Non-Goals
- No MediaMTX version change.
- No storage route or wall-clock scheduler change.
- No new network endpoint.

## Acceptance Gates
- **Architecture:** all media paths depend on Core media contracts, not executable paths.
- **AppSec:** no external media-process launch or executable path search in production media code; no new dependencies.
- **V&V:** all existing tests pass; new native-only ATP tests pass; no open NCR.
- **CM:** branch remains `feature/ffmpeg-nuget`; no unreviewed commit/rebase/merge; `git diff --check` clean; publish artifacts contain native libraries only and no external media executable.
- **Documentation:** `SYSTEM_BOOK.md`, `WP_BOARD.md`, and execution/telemetry evidence are synchronized.

## Evidence Required
- `dotnet build` for affected projects.
- `dotnet test` full solution.
- Production-source scan showing no executable path lookup or media `ProcessStartInfo`.
- Dependency/security audit output.
- CM status/diff/package report.
