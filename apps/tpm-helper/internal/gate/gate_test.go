package gate

import (
	"bytes"
	"encoding/json"
	"github.com/google/go-tpm/tpm2"
	"testing"
)

func TestCanonicalAuthPreservesLeadingZeros(t *testing.T) {
	input := []byte{0, 7, 0, 8, 0, 0, 0, 0}
	if got := canonicalAuth(input); !bytes.Equal(got, []byte{0, 7, 0, 8}) {
		t.Fatal("only trailing TPM authValue padding may be removed")
	}
}

func TestRejectsNoDAAndMutableObject(t *testing.T) {
	p := tpm2.TPMTPublic{Type: tpm2.TPMAlgKeyedHash, NameAlg: tpm2.TPMAlgSHA256, ObjectAttributes: tpm2.TPMAObject{FixedTPM: true, FixedParent: true, UserWithAuth: true}}
	if !ValidSealed(p) {
		t.Fatal("valid template rejected")
	}
	for _, mutate := range []func(*tpm2.TPMTPublic){
		func(p *tpm2.TPMTPublic) { p.ObjectAttributes.NoDA = true }, func(p *tpm2.TPMTPublic) { p.ObjectAttributes.FixedTPM = false }, func(p *tpm2.TPMTPublic) { p.ObjectAttributes.FixedParent = false }, func(p *tpm2.TPMTPublic) { p.ObjectAttributes.AdminWithPolicy = true }, func(p *tpm2.TPMTPublic) { p.ObjectAttributes.UserWithAuth = false }, func(p *tpm2.TPMTPublic) { p.Type = tpm2.TPMAlgRSA },
	} {
		q := p
		mutate(&q)
		if ValidSealed(q) {
			t.Fatal("unsafe object accepted")
		}
	}
}
func TestIPCRejectsExtraFieldsTrailingPacketsAndOversize(t *testing.T) {
	var target struct {
		Operation string `json:"operation"`
	}
	for _, data := range []string{`{"operation":"seal","key":"secret"}`, `{"operation":"seal"} {}`, `null {}`, string(make([]byte, MaxPacket+1))} {
		if DecodeStrict([]byte(data), &target) == nil {
			t.Fatal("unsafe packet accepted")
		}
	}
}
func TestBlobRejectsTrailingTPMBytesAndNamespaceSubstitution(t *testing.T) {
	ns := "12345678-1234-4234-8234-123456789abc"
	p := tpm2.TPMTPublic{Type: tpm2.TPMAlgKeyedHash, NameAlg: tpm2.TPMAlgSHA256, ObjectAttributes: tpm2.TPMAObject{FixedTPM: true, FixedParent: true, UserWithAuth: true}}
	b := Blob{Protocol: Protocol, Namespace: ns, ParentHash: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", Public: tpm2.Marshal(p), Private: []byte{1}}
	encode := func() []byte { v, _ := json.Marshal(b); return v }
	if _, err := ParseBlob(encode(), ns); err != nil {
		t.Fatal(err)
	}
	if _, err := ParseBlob(encode(), "12345678-1234-4234-8234-123456789abd"); err == nil {
		t.Fatal("namespace swap accepted")
	}
	b.Public = append(b.Public, 0)
	if _, err := ParseBlob(encode(), ns); err == nil {
		t.Fatal("noncanonical TPM public accepted")
	}
}
