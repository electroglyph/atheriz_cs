# atheriz fish wrapper: `source ./atheriz.fish` once per session (or from
# ~/.config/fish/config.fish), then `atheriz new test` moves you into the
# created game. A plain `./atheriz.sh new` can never move your shell
# (child-process boundary); this function runs the launcher and cds into
# a freshly created game folder on success.
set -l atheriz_launcher (path resolve (status filename) | path dirname)/atheriz.sh
function atheriz --inherit-variable atheriz_launcher
    ATHERIZ_SOURCED_CHILD=1 "$atheriz_launcher" $argv
    set -l rc $status
    if test $rc -eq 0 -a (count $argv) -ge 2 -a "$argv[1]" = new
        set -l dir ""
        set -l skip ""
        set -l literal 0
        for a in $argv[2..-1]
            if test "$skip" = value
                set skip ""
                continue
            end
            if test "$skip" = bool
                set skip ""
                if contains -- (string lower -- "$a") true false
                    continue
                end
            end
            if test $literal -eq 0
                if contains -- "$a" --help -h '-?' /h '/?'
                    return $rc
                end
                switch "$a"
                    case --
                        set literal 1
                        continue
                    case --port -p --host --telnet-port
                        set skip value
                        continue
                    case --overwrite --force --foreground -f
                        set skip bool
                        continue
                    case '-*'
                        continue
                end
            end
            if test -z "$dir"
                set dir "$a"
            end
        end
        if test -n "$dir" -a -d "$dir"
            set -l CDPATH .
            builtin cd -- "$dir"
        end
    end
    return $rc
end
