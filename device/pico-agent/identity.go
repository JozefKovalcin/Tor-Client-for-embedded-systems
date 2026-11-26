package main

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"math/big"
	"net"
	"os"
	"path/filepath"
	"sync"
	"time"
)

type credentials struct {
	Certificate []byte
	Key         []byte
	SecretHash  string
	Peer        string
}

type deviceState struct {
	mu   sync.Mutex
	path string
	data credentials
	cert tls.Certificate
}

func digest(value []byte) string {
	hash := sha256.Sum256(value)
	return hex.EncodeToString(hash[:])
}

func issueCertificate(name string, server bool) (tls.Certificate, credentials, error) {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return tls.Certificate{}, credentials{}, err
	}
	serial, err := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 128))
	if err != nil {
		return tls.Certificate{}, credentials{}, err
	}
	usage := x509.ExtKeyUsageClientAuth
	if server {
		usage = x509.ExtKeyUsageServerAuth
	}
	now := time.Now()
	template := &x509.Certificate{SerialNumber: serial, Subject: pkix.Name{CommonName: name},
		NotBefore: now.Add(-time.Hour), NotAfter: now.AddDate(10, 0, 0), KeyUsage: x509.KeyUsageDigitalSignature,
		ExtKeyUsage: []x509.ExtKeyUsage{usage}}
	der, err := x509.CreateCertificate(rand.Reader, template, template, &key.PublicKey, key)
	if err != nil {
		return tls.Certificate{}, credentials{}, err
	}
	keyDER, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		return tls.Certificate{}, credentials{}, err
	}
	data := credentials{
		Certificate: pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}),
		Key:         pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: keyDER}),
	}
	cert, err := tls.X509KeyPair(data.Certificate, data.Key)
	return cert, data, err
}

func provision(path string) (*deviceState, string, error) {
	cert, data, err := issueCertificate("Tor PICO", true)
	if err != nil {
		return nil, "", err
	}
	var secret [32]byte
	if _, err := rand.Read(secret[:]); err != nil {
		return nil, "", err
	}
	data.SecretHash = digest(secret[:])
	if err := saveCredentials(path, data, false); err != nil {
		return nil, "", err
	}
	return &deviceState{path: path, data: data, cert: cert}, digest(cert.Certificate[0]) + "." + hex.EncodeToString(secret[:]), nil
}

func loadCredentials(path string) (*deviceState, error) {
	info, err := os.Lstat(path)
	if err != nil {
		return nil, err
	}
	if !info.Mode().IsRegular() || info.Mode().Perm() != 0600 || info.Size() > 16384 {
		return nil, errors.New("invalid private device state file")
	}
	file, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	var data credentials
	if err := json.NewDecoder(io.LimitReader(file, 16384)).Decode(&data); err != nil {
		return nil, errors.New("invalid device state")
	}
	if !((isDigest(data.Peer) && data.SecretHash == "") || (data.Peer == "" && isDigest(data.SecretHash))) {
		return nil, errors.New("invalid pairing state")
	}
	cert, err := tls.X509KeyPair(data.Certificate, data.Key)
	if err != nil {
		return nil, errors.New("invalid device certificate")
	}
	return &deviceState{path: path, data: data, cert: cert}, nil
}

func saveCredentials(path string, data credentials, replace bool) error {
	dir, err := os.Open(filepath.Dir(path))
	if err != nil {
		return err
	}
	defer dir.Close()
	temp, err := os.CreateTemp(dir.Name(), ".device-")
	if err != nil {
		return err
	}
	defer os.Remove(temp.Name())
	writeErr := json.NewEncoder(temp).Encode(data)
	if writeErr == nil {
		writeErr = temp.Sync()
	}
	if err := errors.Join(writeErr, temp.Close()); err != nil {
		return err
	}
	if replace {
		err = os.Rename(temp.Name(), path)
	} else {
		err = os.Link(temp.Name(), path)
	}
	if err != nil {
		return err
	}
	return dir.Sync()
}

func isDigest(value string) bool {
	decoded, err := hex.DecodeString(value)
	return err == nil && len(decoded) == 32
}

func (device *deviceState) pair(peer, code string) bool {
	device.mu.Lock()
	defer device.mu.Unlock()
	if device.data.Peer != "" {
		return device.data.Peer == peer
	}
	secret, err := hex.DecodeString(code)
	if err != nil || len(secret) != 32 ||
		subtle.ConstantTimeCompare([]byte(digest(secret)), []byte(device.data.SecretHash)) != 1 {
		return false
	}
	data := device.data
	data.Peer, data.SecretHash = peer, ""
	if err := saveCredentials(device.path, data, true); err != nil {
		return false
	}
	device.data = data
	return true
}

func (device *deviceState) paired(peer string) bool {
	device.mu.Lock()
	defer device.mu.Unlock()
	return device.data.Peer == peer
}

func (device *deviceState) usbID() {
	serial := sha256.Sum256(device.cert.Certificate[0])
	deviceMAC, hostMAC := net.HardwareAddr(serial[8:14]), net.HardwareAddr(serial[14:20])
	deviceMAC[0] = deviceMAC[0]&0xfc | 2
	hostMAC[0] = hostMAC[0]&0xfc | 2
	fmt.Printf("%x %s %s\n", serial[:8], deviceMAC, hostMAC)
}
