package main

import (
	"encoding/json"
	"fmt"
	"strconv"
	"strings"
)

// The fake tmux's messaging extensions (docs/features/process-messaging.md). Real tmux semantics are
// kept wherever tmux has the command:
//
//   - list-panes -a / -s lists every pane the daemon has, not only the caller's window, and any
//     list-panes format may use the BeagleTerm variables #{beagle_process_id}, #{beagle_address},
//     #{beagle_state}, #{beagle_kind}, #{beagle_accepts_typed}, #{beagle_unread}, #{beagle_desktop}
//     (prefixed so they never shadow a tmux variable).
//   - wait-for [-L|-S|-U] channel has tmux's semantics (it was a no-op).
//
// And two commands tmux does not have, named so neither is mistaken for one it does (tmux's
// show-messages is its server log):
//
//   - send-message [-t target] [-T] [-I] [-n] [-r msgid] text…   to a pane, a window (@N: the team), or a name
//   - read-messages [-p] [-w seconds] [-n max] [-F format]       this pane's mailbox (-p peeks)

// messageCommand handles the commands above; handled is false for everything else.
func (r *tmuxRun) messageCommand(name string, args []string) (code int, handled bool) {
	switch name {
	case "list-panes":
		o := parseTmuxOpts(args, "tFf")
		if !o.flags['a'] && !o.flags['s'] && !strings.Contains(o.vals['F'], "beagle_") {
			return 0, false
		}
		return r.listPanesWithDirectory(o), true
	case "wait-for":
		return r.waitFor(parseTmuxOpts(args, "")), true
	case "send-message", "sendmsg":
		return r.sendMessage(parseTmuxOpts(args, "tr")), true
	case "read-messages", "readmsg":
		return r.readMessages(parseTmuxOpts(args, "wnF")), true
	}
	return 0, false
}

// connection is the daemon connection, dialled on first use (as call does).
func (r *tmuxRun) connection() (tmuxCaller, error) {
	if r.conn == nil {
		c, err := r.daemon()
		if err != nil {
			return nil, err
		}
		r.conn = c
	}
	return r.conn, nil
}

func (r *tmuxRun) directory() (msgDirectory, error) {
	var dir msgDirectory
	raw, err := r.call("msg.directory", map[string]any{})
	if err != nil {
		return dir, err
	}
	err = json.Unmarshal(raw, &dir)
	return dir, err
}

// beagleVars are the BeagleTerm format variables of one directory row.
func beagleVars(row *msgDirRow) map[string]string {
	v := map[string]string{
		"beagle_process_id": row.ProcessID, "beagle_address": row.Address, "beagle_state": row.State,
		"beagle_kind": row.Kind, "beagle_accepts_typed": boolStr(row.Accepts.Typed),
		"beagle_unread": strconv.Itoa(row.Unread), "beagle_desktop": "",
	}
	if row.Desktop != nil {
		v["beagle_desktop"] = row.Desktop.Name
	}
	return v
}

// listPanesWithDirectory is list-panes when it needs the daemon's directory: -a (every window), -s (the
// one session, which here is every window too), or a format naming a beagle_ variable.
func (r *tmuxRun) listPanesWithDirectory(o tmuxOpts) int {
	dir, err := r.directory()
	if err != nil {
		return r.fail("%v", err)
	}
	byProcess := map[string]*msgDirRow{}
	for i := range dir.Processes {
		byProcess[dir.Processes[i].ProcessID] = &dir.Processes[i]
	}
	all := o.flags['a'] || o.flags['s']
	var windows []string
	if all {
		windows = directoryWindows(dir)
	} else {
		target, err := r.paneTarget(o.vals['t'])
		if err != nil {
			return r.fail("%v", err)
		}
		windows = []string{target}
	}
	format := o.vals['F']
	if format == "" {
		// tmux's own default for -a / -s names the window as well as the pane.
		format = "#{session_name}:#{window_index}.#{pane_index}: [#{pane_width}x#{pane_height}] #{pane_id}#{?pane_active, (active),}"
	}
	for _, wt := range windows {
		w, err := r.window(wt)
		if err != nil {
			if all {
				continue // the window closed between the two reads
			}
			return r.fail("%v", err)
		}
		for i := range w.Panes {
			vars := r.paneVars(w, &w.Panes[i])
			if row := byProcess[w.Panes[i].ProcessID]; row != nil {
				for k, v := range beagleVars(row) {
					vars[k] = v
				}
			}
			fmt.Fprintln(r.out, expandFormat(format, vars))
		}
	}
	return 0
}

// waitFor is tmux's wait-for: -S signal, -L lock, -U unlock, else wait. It waits as long as tmux would
// (the daemon caps one wait at ten minutes, so a longer one is re-issued).
func (r *tmuxRun) waitFor(o tmuxOpts) int {
	if len(o.rest) != 1 {
		return r.fail("usage: wait-for [-L|-S|-U] channel")
	}
	method := "msg.waitFor"
	switch {
	case o.flags['S']:
		method = "msg.signal"
	case o.flags['L']:
		method = "msg.lock"
	case o.flags['U']:
		method = "msg.unlock"
	}
	for {
		raw, err := r.call(method, map[string]any{"channel": o.rest[0]})
		if err != nil {
			return r.fail("%s", msgRefusalText(err))
		}
		var res struct {
			TimedOut bool `json:"timedOut"`
		}
		_ = json.Unmarshal(raw, &res)
		if !res.TimedOut {
			return 0
		}
	}
}

func (r *tmuxRun) sendMessage(o tmuxOpts) int {
	if len(o.rest) == 0 {
		return r.fail("usage: send-message [-t target] [-T] [-I] [-n] [-r message-id] text")
	}
	// The sender is this pane's terminal, which the daemon knows from its token.
	params := map[string]any{"text": strings.Join(o.rest, " ")}
	if reply := o.vals['r']; reply != "" {
		params["replyTo"] = reply
	}
	if t := o.vals['t']; t != "" {
		to := t
		if !strings.HasPrefix(t, "%") && !strings.HasPrefix(t, "@") && t != "*" {
			// A tmux target (window.pane) resolves to a pane; anything else is a name the daemon looks up.
			if pane, err := r.paneTarget(t); err == nil {
				to = pane
			}
		}
		params["to"] = to
	} else if o.vals['r'] == "" {
		return r.fail("send-message: -t target is required (or -r to reply)")
	}
	if o.flags['T'] || o.flags['I'] || o.flags['n'] {
		params["mode"] = "typed"
		if o.flags['I'] {
			params["interrupt"] = true
		}
		if o.flags['n'] {
			params["submit"] = false
		}
	}
	conn, err := r.connection()
	if err != nil {
		return r.fail("%v", err)
	}
	reply, err := sendMessage(conn, params)
	if err != nil {
		return r.fail("%s", msgRefusalText(err))
	}
	if !printDeliveries(r.out, r.errOut, reply) {
		return 1
	}
	return 0
}

func (r *tmuxRun) readMessages(o tmuxOpts) int {
	// The mailbox is this pane's terminal's, which the daemon knows from its token; outside one it refuses.
	params := map[string]any{"peek": o.flags['p']}
	if !o.flags['p'] {
		params["willAck"] = true
	}
	if w := o.vals['w']; w != "" {
		secs, err := strconv.ParseFloat(w, 64)
		if err != nil || secs < 0 {
			return r.fail("read-messages: invalid -w %q", w)
		}
		params["waitMs"] = int(secs * 1000)
	}
	if n := o.vals['n']; n != "" {
		v, err := strconv.Atoi(n)
		if err != nil || v < 1 {
			return r.fail("read-messages: invalid -n %q", n)
		}
		params["max"] = v
	}
	raw, err := r.call("msg.recv", params)
	if err != nil {
		return r.fail("%s", msgRefusalText(err))
	}
	var reply msgRecvReply
	if err := json.Unmarshal(raw, &reply); err != nil {
		return r.fail("%v", err)
	}
	if f := o.vals['F']; f != "" {
		for _, m := range reply.Messages {
			fmt.Fprintln(r.out, expandFormat(f, messageVars(m)))
		}
	} else {
		printMessages(r.out, reply.Messages)
	}
	if !o.flags['p'] {
		if err := ackRead(r.call, reply.Messages, ""); err != nil {
			fmt.Fprintf(r.errOut, "read-messages: these may be shown again: %s\n", msgRefusalText(err))
		}
	}
	return 0
}

// messageVars are read-messages -F's variables.
func messageVars(m msgMessage) map[string]string {
	v := map[string]string{
		"message_id": m.MessageID, "message_thread": m.Thread, "message_text": m.Text, "message_mode": m.Mode,
		"message_from": m.From.Address, "message_from_name": "", "message_reply_to": "", "message_time": m.SentAt,
	}
	if m.From.Name != nil {
		v["message_from_name"] = *m.From.Name
	}
	if m.ReplyTo != nil {
		v["message_reply_to"] = *m.ReplyTo
	}
	return v
}
