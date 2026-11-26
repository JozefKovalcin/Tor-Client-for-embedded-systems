package main

import (
	"bufio"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestPairingAndBoardStatus(t *testing.T) {
	dir := t.TempDir()
	state, code, err := provision(filepath.Join(dir, "device.json"))
	if err != nil {
		t.Fatal(err)
	}
	onion := strings.Repeat("a", 56) + ".onion"
	hostfile := filepath.Join(dir, "hostname")
	if err := os.WriteFile(hostfile, []byte(onion+"\n"), 0600); err != nil {
		t.Fatal(err)
	}
	server := &agent{device: state, hostname: hostfile}
	first, _, err := issueCertificate("first", false)
	if err != nil {
		t.Fatal(err)
	}
	other, _, err := issueCertificate("other", false)
	if err != nil {
		t.Fatal(err)
	}
	fingerprint, secret, ok := strings.Cut(code, ".")
	if !ok {
		t.Fatal("missing device fingerprint")
	}
	ask := func(cert tls.Certificate, command string) string {
		t.Helper()
		listener, err := net.Listen("tcp", "127.0.0.1:0")
		if err != nil {
			t.Fatal(err)
		}
		defer listener.Close()
		go func() {
			conn, err := listener.Accept()
			if err == nil {
				server.handle(conn)
			}
		}()
		client, err := tls.DialWithDialer(&net.Dialer{Timeout: time.Second}, "tcp",
			listener.Addr().String(), &tls.Config{
				MinVersion: tls.VersionTLS13, Certificates: []tls.Certificate{cert},
				InsecureSkipVerify: true,
				VerifyPeerCertificate: func(chain [][]byte, _ [][]*x509.Certificate) error {
					if len(chain) != 1 || fingerprint != digest(chain[0]) {
						return fmt.Errorf("unexpected device certificate")
					}
					return nil
				},
			})
		if err != nil {
			t.Fatal(err)
		}
		defer client.Close()
		_ = client.SetDeadline(time.Now().Add(time.Second))
		fmt.Fprintln(client, command)
		answer, err := bufio.NewReader(client).ReadString('\n')
		if err != nil {
			t.Fatal(err)
		}
		return answer
	}
	if got := ask(first, "STATUS"); got != "ERR unpaired\n" {
		t.Fatal(got)
	}
	if got := ask(first, "PAIR "+hex.EncodeToString(make([]byte, 32))); got != "ERR pairing\n" {
		t.Fatal(got)
	}
	if got := ask(first, "PAIR "+secret); got != "OK\n" {
		t.Fatal(got)
	}
	if got := ask(first, "PAIR "+secret); got != "OK\n" {
		t.Fatal(got)
	}
	if got := ask(other, "PAIR "+secret); got != "ERR pairing\n" {
		t.Fatal(got)
	}
	if got := ask(other, "STATUS"); got != "ERR unpaired\n" {
		t.Fatal(got)
	}
	if got := ask(first, "STATUS"); !strings.Contains(got, onion) || strings.Contains(got, secret) {
		t.Fatal(got)
	}
	if got := ask(first, "CONNECT example.com"); got != "ERR destination\n" {
		t.Fatal(got)
	}
}

func TestReadLineIsBounded(t *testing.T) {
	for _, input := range []string{strings.Repeat("x", 1024) + "\n", "STATUS", "STATUS\r\n", "x\x00\n"} {
		if _, err := readLine(bufio.NewReaderSize(strings.NewReader(input), 256)); err == nil {
			t.Fatalf("accepted invalid line of %d bytes", len(input))
		}
	}
	if got, err := readLine(bufio.NewReader(strings.NewReader("STATUS\n"))); err != nil || got != "STATUS" {
		t.Fatalf("%q, %v", got, err)
	}
	if _, err := readLine(bufio.NewReader(strings.NewReader(""))); err != io.EOF {
		t.Fatal(err)
	}
}
