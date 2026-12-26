# graphify-gate.ps1 - PreToolUse hook: blocks BROAD code exploration (CLAUDE.md, section 21).
# Taken from MK MG and adapted: C# sources lie in the repo root, PowerShell tool is covered too.
# Targeted ops (one file, one subfolder, filtering another command's output) pass through.
# Output: JSON permissionDecision=deny on block; nothing = normal permission flow.
# ASCII only: survives Windows PowerShell 5.1 encodings.

$ErrorActionPreference = 'Stop'

function Allow { exit 0 }

function Deny {
  $hint = 'BLOCKED: broad code exploration. EveMark rule: use the graph first. Run: graphify query "<what you look for>" (or graphify explain "<node>", graphify path "A" "B"). Then read or grep one specific file.'
  @{ hookSpecificOutput = @{
      hookEventName            = 'PreToolUse'
      permissionDecision       = 'deny'
      permissionDecisionReason = $hint
  } } | ConvertTo-Json -Depth 6 -Compress
  exit 0
}

$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) { Allow }
try { $in = $raw | ConvertFrom-Json } catch { Allow }

$ti   = $in.tool_input
$root = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent).Replace('\', '/').TrimEnd('/')

# Broad = empty, the repo root itself, or a recursive glob.
function Is-Broad([string]$p) {
  if ([string]::IsNullOrWhiteSpace($p)) { return $true }
  $p = $p.Trim().Trim('"', "'").Replace('\', '/').TrimEnd('/')
  return ($p -in @('', '.', '*', $root)) -or ($p -match '\*\*')
}

switch ([string]$in.tool_name) {
  'Grep' {
    if (-not (Is-Broad ([string]$ti.path))) { Allow }
    # an exact file name in glob is a targeted search
    $glob = [string]$ti.glob
    if ($glob -and $glob -notmatch '[*?{\[]') { Allow }
    Deny
  }
  'Glob' {
    if (-not (Is-Broad ([string]$ti.path))) { Allow }
    if ([string]$ti.pattern -match '\*\*') { Deny }
    Allow
  }
  { $_ -in 'Bash', 'PowerShell' } {
    $cmd = [string]$ti.command
    # each statement on its own; a search after a pipe only filters output
    foreach ($part in ($cmd -split '&&|\|\||;|\r?\n')) {
      $head = ($part -split '\|')[0].Trim()
      if ($head -match '^(grep|rg|ag|ack|findstr|Select-String|sls|git\s+grep)\b') {
        if ($head -match '\*\.(cs|html|js|css|json|md)\b') { Deny }
        if ($head -match '\s-[A-Za-z]*[rR]\b|--recursive|\*\*') { Deny }
        # no concrete file named => whole project
        if ($head -notmatch '[\w\-]\.(cs|csproj|html|js|css|json|md|mdc|txt|log|ps1)\b') { Deny }
      }
      if ($part -match '(Get-ChildItem|gci)\b[^|]*-r' -and $part -match 'Select-String|\bsls\b') { Deny }
    }
    Allow
  }
}
Allow
