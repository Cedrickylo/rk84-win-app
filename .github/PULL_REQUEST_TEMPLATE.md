## Summary

<!-- Describe what this PR changes and why. -->

## Type of Change
- [ ] Bug fix
- [ ] New feature
- [ ] UI / UX improvement
- [ ] Hardware PID / protocol update
- [ ] Documentation / CI

## Verification Checklist
- [ ] `dotnet build RK84Lighting.sln -c Release` succeeds with 0 warnings and 0 errors
- [ ] `dotnet test RK84Lighting.sln -c Release` passes all unit tests
- [ ] Verified live behavior on RK84 hardware (if touching HID, sync, or lighting UI)
- [ ] Checked both Dark and Light themes and window resizing (text wraps cleanly)
