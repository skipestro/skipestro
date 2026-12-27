# Dot-sourced by publish.ps1.

# The version of a build: GitVersion's for the commit, which knows nothing of changes that are not committed. A build with such
# changes gets the time as well, as nobody takes a build of the version they have. It is newer than the commit's own
# build and the ones before it, and older than that of the next commit.
function Get-BuildVersion($GitVersion, [bool]$Changed, [DateTime]$Time) {
    if (-not $Changed) { return $GitVersion.SemVer }

    # In UTC, so that a later build is a newer one when the clocks change too.
    $mark = "wip-$($Time.ToUniversalTime().ToString('yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture))"
    if ($GitVersion.PreReleaseTag) { return "$($GitVersion.SemVer).$mark" }

    # A pre-release of a release would be older than it, so this is one of the next.
    "$($GitVersion.Major).$($GitVersion.Minor).$($GitVersion.Patch + 1)-$mark"
}
