# Containers that nobody uses are stopped

A test database, a demo site, a one-off `docker run`: containers stay up after the work that needed them, and keep memory and
processor time. The session server of each Linux host (WSL and SSH hosts included) can stop those that nobody uses, and starts them
again when they are needed. It stops a container and never removes one, so its data stays.

It is a host duty with a mode of its own, and it ships in **report**: it writes down what it would stop, and stops nothing.

| Mode | What it does |
|---|---|
| `off` | It does not look. |
| `report` | It looks every two minutes and writes down each time something would have been stopped. |
| `auto` | It stops what is due, at most *limit* compose projects or single containers in one pass (5 unless you change it). |

Change it in the Fleet panel under **Idle containers**, for each connected host, or with `bctl containers setting auto --limit 3`. The variable
`BEAGLE_CONTAINER_STOP` in the server's environment fixes the mode, and the setting can then not be changed.

## Which containers it may stop

None, until you say so. Either a container says itself who it is for, with a label:

| Label | Meaning |
|---|---|
| `beagleterm.owner=<name>` | It was made for this project, person or task, and may be stopped while nobody uses it. |
| `beagleterm.used-by=<repo>,<repo>` | As above, and a live run of one of these repositories counts as use, whether it is connected at the moment or not. |
| `beagleterm.keep=<reason>` | It stays up, whatever else names it. |

or `containers.kdl` in the server's data folder (`BeagleTerm.SessionServer --paths`) names it:

```kdl
project "shop repo=shop"           // a compose project, stopped and started as a whole
container "test-db-* cpu=0.1"      // containers by name; up to 0.1 of a core counts as quiet
keep "mail the inbox of the team"  // a whole name, and why; wins over every other line
one-off "on"                       // also what a plain docker run left behind
owner-label "com.example.owner"    // another label that says who a container is for
idle-minutes "30"                  // how long nobody has to use it, at least 5
```

`*` and `?` stand for any characters in a `project` or `container`. `repo=` can be given several times. The first line that names a container
counts. A change counts within a minute; a file with a mistake keeps what counted before, and at a start nothing is stopped until it is mended.

A one-off has no compose project, no restart policy and no line of its own. One with a named volume keeps data, so it is left alone until a line names it.
A compose project counts as labelled only when each of its running containers says who it is for.

## What counts as use

- an open connection from outside to a port it listens on (one it holds to itself does not count);
- a live run or hold of tman that has a `repo` label of one of its repositories, or a label `container=<name>`, or that started it (`tman.run`);
- a running `docker` or `podman` command that names it, or a compose command in its project;
- more than 0.02 cores of processor time since the last look, or what its line says after `cpu=`;
- a start less than the idle time ago.

Only when none of these was seen for the whole idle time, at every look, is it due. The time is counted anew after the session server restarts.

**What can't be told counts as use.** Connections, processor time or runs that can't be read, a container on the host's own network, or one
whose processes are in another VM (Docker Desktop): it stays up and is listed as `unproven`, with the reason.

An `unproven` container is a gap in this duty and not a question for you. `bctl containers --json` carries each one with its reason, for whatever
reviews the state of your machines.

## What is written down, and the way back

Each stop is written to `container-stops.json` in the data folder before it is done, with the restart policy the container had. A stop that
was cut off, by a restart of the server or an error, is finished by the next pass, or taken back when the container is in use by then. A
restart policy `always` or `unless-stopped` is set to `no` for as long as the container is stopped, since the runtime would start it again.

`bctl containers` lists every running container with its state and the reason, and what was stopped:

```
bctl containers                  # used, idle, due, stays or unproven, and why
bctl containers start shop       # start it again; returns when its health check passes
bctl containers stop-idle        # one pass now
```

It is started again, with the restart policy it had:

- by `bctl containers start <name>`, the MCP tool `container_start` or **Start again** in the Fleet panel. Any terminal or agent may do that;
- by itself, when a live tman run has the label `container=<name>`. A run of the repository alone does not start it: that would keep it up for work that does not need it;
- by you, with `docker start`: the next pass gives it its restart policy back.

Stopping now and the setting are the user's and the operator's; a terminal is refused. The states: [container-idle-stop](../states/container-idle-stop.md).

## Where

`src/BeagleTerm.SessionServer/Containers/`: `ContainerRules` (which, and what is use), `ContainerIdleStop` (the passes), `ContainerStopLog` (the
record), `LinuxContainerHost` (`/proc`, cgroups and the runtime's command), `ContainerRpcHandler` (`container.*`). The mode and the
passes are `HostDuties/HostDuty`'s, shared with the clean-up of leftover processes.
