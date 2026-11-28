# atheriz fish wrapper: `source ./atheriz.fish` once per session (or from
# ~/.config/fish/config.fish), then `atheriz new test` moves you into the
# created game. A plain `./atheriz.sh new` can never move your shell
# (child-process boundary); this function runs the launcher and cds into
# a freshly created game folder on success.
function atheriz
    ./atheriz.sh $argv
    set -l rc $status
    if test $rc -eq 0 -a (count $argv) -ge 2 -a "$argv[1]" = new
        set -l dir ""
        set -l skip 0
        for a in $argv[2..-1]
            if test $skip -eq 1
                set skip 0
                continue
            end
            switch $a
                case --port -p --host --telnet-port
                    set skip 1
                case '-*'
                case '*'
                    set dir $a
                    break
            end
        end
        if test -n "$dir" -a -d "$dir"
            cd "$dir"
        end
    end
    return $rc
end
