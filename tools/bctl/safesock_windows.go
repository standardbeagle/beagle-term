package main

import "net"

// On Windows the daemon's socket directory is under the user's profile and its ACL is the user's; the directory-owner
// and peer-process checks are LocalDaemonProof's on the C# side and are not repeated here yet.
func whyNotSafeToConnect(socketPath string) string           { return "" }
func whyNotPrivateDir(dir string) string                     { return "" }
func whyNotSecretFile(path string) string                    { return "" }
func whyNotSamePeer(conn net.Conn, socketPath string) string { return "" }
