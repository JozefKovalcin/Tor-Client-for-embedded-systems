package main

import (
	"bufio"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"time"
)

const (
	address      = "fe80::70:6f:1"
	port         = 17443
	onionBackend = "127.0.0.1:17681"
)

type agent struct {
	device        *deviceState
	hostname      string
	controlSocket string
	cookiePath    string
	socks         string
	incoming      chan net.Conn
}

type status struct {
	Onion     string `json:"onion,omitempty"`
	Bootstrap *int   `json:"bootstrap"`
	Ethernet  bool   `json:"ethernet"`
}

func readLine(reader *bufio.Reader) (string, error) {
	line, err := reader.ReadSlice('\n')
	if err != nil {
		return "", err
	}
	if len(line) > 256 {
		return "", errors.New("command is too long")
	}
	line = line[:len(line)-1]
	for _, character := range line {
		if character < ' ' || character > '~' {
			return "", errors.New("invalid command")
		}
	}
	return string(line), nil
}

func validOnion(value string) bool {
	if len(value) != 62 || !strings.HasSuffix(value, ".onion") {
		return false
	}
	for _, letter := range value[:56] {
		if !(letter >= 'a' && letter <= 'z' || letter >= '2' && letter <= '7') {
			return false
		}
	}
	return true
}

func (a *agent) handle(raw net.Conn) {
	defer raw.Close()
	_ = raw.SetDeadline(time.Now().Add(5 * time.Second))
	conn := tls.Server(raw, &tls.Config{Certificates: []tls.Certificate{a.device.cert},
		MinVersion: tls.VersionTLS13, ClientAuth: tls.RequireAnyClientCert})
	if err := conn.Handshake(); err != nil {
		return
	}
	cert := conn.ConnectionState().PeerCertificates[0]
	now := time.Now()
	if now.Before(cert.NotBefore) || now.After(cert.NotAfter) {
		return
	}
	peer := digest(cert.Raw)
	reader := bufio.NewReaderSize(conn, 256)
	line, err := readLine(reader)
	if err != nil {
		return
	}
	command, argument, _ := strings.Cut(line, " ")
	if command == "PAIR" {
		if a.device.pair(peer, argument) {
			fmt.Fprintln(conn, "OK")
		} else {
			fmt.Fprintln(conn, "ERR pairing")
		}
		return
	}
	if !a.device.paired(peer) {
		fmt.Fprintln(conn, "ERR unpaired")
		return
	}
	switch {
	case line == "STATUS":
		show := status{Bootstrap: bootstrapProgress(a.controlSocket, a.cookiePath)}
		if name, err := os.ReadFile(a.hostname); err == nil && validOnion(strings.TrimSpace(string(name))) {
			show.Onion = strings.TrimSpace(string(name))
		}
		carrier, _ := os.ReadFile("/sys/class/net/eth0/carrier")
		show.Ethernet = strings.TrimSpace(string(carrier)) == "1"
		_ = json.NewEncoder(conn).Encode(show)
	case command == "CONNECT":
		if !validOnion(argument) {
			fmt.Fprintln(conn, "ERR destination")
			return
		}
		_ = conn.SetDeadline(time.Now().Add(135 * time.Second))
		outbound, err := dialOnion(a.socks, argument)
		if err != nil {
			fmt.Fprintln(conn, "ERR tor")
			return
		}
		a.bridge(conn, reader, outbound)
	case line == "ACCEPT":
		_ = conn.SetDeadline(time.Now().Add(8 * time.Second))
		select {
		case inbound := <-a.incoming:
			a.bridge(conn, reader, inbound)
		case <-time.After(5 * time.Second):
			fmt.Fprintln(conn, "ERR idle")
		}
	default:
		fmt.Fprintln(conn, "ERR command")
	}
}

func (a *agent) bridge(host *tls.Conn, reader *bufio.Reader, onion net.Conn) {
	defer onion.Close()
	if _, err := fmt.Fprintln(host, "OK"); err != nil {
		return
	}
	_ = host.SetDeadline(time.Time{})
	_ = onion.SetDeadline(time.Time{})
	done := make(chan struct{})
	go func() {
		if _, err := io.Copy(onion, reader); err != nil {
			onion.Close()
		} else if tcp, ok := onion.(*net.TCPConn); ok {
			_ = tcp.CloseWrite()
		}
		close(done)
	}()
	if _, err := io.Copy(host, onion); err != nil {
		host.Close()
	} else {
		_ = host.CloseWrite()
	}
	// Bound abandoned half-closed connections while preserving the reverse direction.
	_ = host.SetReadDeadline(time.Now().Add(time.Minute))
	<-done
}

func (a *agent) serve(interfaceName string) error {
	if !strings.HasPrefix(interfaceName, "torncm") {
		return errors.New("expected the dedicated USB network interface")
	}
	iface, err := net.InterfaceByName(interfaceName)
	if err != nil {
		return err
	}
	listener, err := net.ListenTCP("tcp6", &net.TCPAddr{IP: net.ParseIP(address), Port: port, Zone: iface.Name})
	if err != nil {
		return err
	}
	defer listener.Close()
	incoming, err := net.Listen("tcp4", onionBackend)
	if err != nil {
		return err
	}
	defer incoming.Close()
	a.incoming = make(chan net.Conn)
	go func() {
		for {
			conn, err := incoming.Accept()
			if err != nil {
				return
			}
			select {
			case a.incoming <- conn:
			default:
				conn.Close()
			}
		}
	}()
	slots := make(chan struct{}, 16)
	for {
		conn, err := listener.Accept()
		if err != nil {
			return err
		}
		select {
		case slots <- struct{}{}:
			go func() { defer func() { <-slots }(); a.handle(conn) }()
		default:
			conn.Close()
		}
	}
}

func run(args []string) error {
	if len(args) == 2 && args[0] == "provision" {
		_, code, err := provision(args[1])
		if err == nil {
			fmt.Println(code)
		}
		return err
	}
	if len(args) == 2 && args[0] == "usb-id" {
		state, err := loadCredentials(args[1])
		if err == nil {
			state.usbID()
		}
		return err
	}
	if len(args) != 3 || args[0] != "serve" {
		return errors.New("usage: pico-agent provision STATE | usb-id STATE | serve STATE USB_INTERFACE")
	}
	state, err := loadCredentials(args[1])
	if err != nil {
		return err
	}
	torState := "/var/lib/tor"
	if configured := os.Getenv("PICO_TOR_STATE"); configured != "" {
		torState = configured
	}
	torRuntime := "/run/tor-pico"
	if configured := os.Getenv("PICO_TOR_RUNTIME"); configured != "" {
		torRuntime = configured
	}
	a := &agent{device: state, hostname: filepath.Join(torState, "pico-onion", "hostname"),
		controlSocket: filepath.Join(torRuntime, "control"), cookiePath: filepath.Join(torRuntime, "control.cookie"),
		socks: "127.0.0.1:19050"}
	return a.serve(args[2])
}

func main() {
	if err := run(os.Args[1:]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
