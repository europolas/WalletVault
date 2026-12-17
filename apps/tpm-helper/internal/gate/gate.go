// Package gate implements the sealed-data boundary using Google's TPM stack.
// No hierarchy ownership, DA reconfiguration, persistent-handle allocation or
// software unsealing is performed here. Transport/parent ownership is explicit.
package gate

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"runtime"

	"github.com/google/go-tpm/tpm2"
	"github.com/google/go-tpm/tpm2/transport"
)

const Protocol = "WalletVault/TPMSealed/1"
const VerifiedProtocol = "WalletVault/TPMSealed/2"
const EccProtocol = "WalletVault/TPMSealed/3"
const MaxPacket = 24000

var ErrInvalid = errors.New("TPM_FORMAT_REJECTED")
var ErrBudget = errors.New("TPM_DA_BUDGET_UNAVAILABLE")

type Blob struct {
	Protocol   string `json:"protocol"`
	Namespace  string `json:"namespace"`
	ParentHash string `json:"parent_hash"`
	Public     []byte `json:"public"`
	Private    []byte `json:"private"`
}

type Parent struct {
	TPM       transport.TPM
	Handle    tpm2.TPMHandle
	Namespace string
	ECC       bool
	Close     func() error
	// Set only if this very invocation created the named CNG key. Used by the
	// synthetic qualification tool, never for deleting an existing vault parent.
	DestroyCreated func() error
}

func Wipe(data []byte) { clear(data); runtime.KeepAlive(data) }

func NamespaceOK(value string) bool {
	if len(value) != 36 {
		return false
	}
	for i, c := range value {
		if i == 8 || i == 13 || i == 18 || i == 23 {
			if c != '-' {
				return false
			}
			continue
		}
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') {
			return false
		}
	}
	return true
}

func DecodeStrict(data []byte, value any) error {
	if len(data) == 0 || len(data) > MaxPacket {
		return ErrInvalid
	}
	d := json.NewDecoder(bytes.NewReader(data))
	d.DisallowUnknownFields()
	if err := d.Decode(value); err != nil {
		return ErrInvalid
	}
	var trailing any
	if d.Decode(&trailing) != io.EOF {
		return ErrInvalid
	}
	return nil
}

func ParseBlob(data []byte, namespace string) (*Blob, error) {
	var b Blob
	if DecodeStrict(data, &b) != nil || (b.Protocol != Protocol && b.Protocol != VerifiedProtocol && b.Protocol != EccProtocol) || b.Namespace != namespace || !NamespaceOK(namespace) || len(b.ParentHash) != 64 || len(b.Public) == 0 || len(b.Public) > 1024 || len(b.Private) == 0 || len(b.Private) > 4096 {
		return nil, ErrInvalid
	}
	if _, err := hex.DecodeString(b.ParentHash); err != nil {
		return nil, ErrInvalid
	}
	public, err := tpm2.Unmarshal[tpm2.TPMTPublic](b.Public)
	if err != nil || !bytes.Equal(tpm2.Marshal(*public), b.Public) || !ValidSealed(*public) {
		return nil, ErrInvalid
	}
	return &b, nil
}

// NoDA MUST remain false. Auth is never merely a software comparison.
func ValidSealed(p tpm2.TPMTPublic) bool {
	return p.Type == tpm2.TPMAlgKeyedHash && p.NameAlg == tpm2.TPMAlgSHA256 && bytes.Equal(tpm2.Marshal(p.ObjectAttributes), []byte{0, 0, 0, 0x52}) && len(p.AuthPolicy.Buffer) == 0
}

func (p Parent) read() (*tpm2.ReadPublicResponse, tpm2.TPMTPublic, string, error) {
	if !NamespaceOK(p.Namespace) || p.TPM == nil {
		return nil, tpm2.TPMTPublic{}, "", ErrInvalid
	}
	r, err := (tpm2.ReadPublic{ObjectHandle: p.Handle}).Execute(p.TPM)
	if err != nil {
		return nil, tpm2.TPMTPublic{}, "", err
	}
	public, err := r.OutPublic.Contents()
	if err != nil {
		return nil, tpm2.TPMTPublic{}, "", err
	}
	a := public.ObjectAttributes
	if public.NameAlg != tpm2.TPMAlgSHA256 || !a.Restricted || !a.Decrypt || !a.FixedTPM || !a.FixedParent || (public.Type != tpm2.TPMAlgRSA && public.Type != tpm2.TPMAlgECC) {
		return nil, tpm2.TPMTPublic{}, "", ErrInvalid
	}
	if p.ECC {
		if public.Type != tpm2.TPMAlgECC {
			return nil, tpm2.TPMTPublic{}, "", ErrInvalid
		}
		params, err := public.Parameters.ECCDetail()
		if err != nil || params.CurveID != tpm2.TPMECCNistP256 {
			return nil, tpm2.TPMTPublic{}, "", ErrInvalid
		}
	} else if public.Type != tpm2.TPMAlgRSA {
		return nil, tpm2.TPMTPublic{}, "", ErrInvalid
	}
	hash := sha256.Sum256(tpm2.Marshal(*public))
	return r, *public, hex.EncodeToString(hash[:]), nil
}

func (p Parent) session(pub tpm2.TPMTPublic, auth []byte, direction func() tpm2.AuthOption) (tpm2.Session, func() error, error) {
	return tpm2.HMACSession(p.TPM, tpm2.TPMAlgSHA256, 32, tpm2.Auth(auth), tpm2.Salted(p.Handle, pub), direction())
}

func inOut() tpm2.AuthOption { return tpm2.AESEncryption(256, tpm2.EncryptInOut) }
func out() tpm2.AuthOption   { return tpm2.AESEncryption(256, tpm2.EncryptOut) }

func (p Parent) Seal(key, auth []byte) ([]byte, error) {
	if len(key) != 32 || len(auth) != 8 || auth[0] >= 16 {
		return nil, ErrInvalid
	}
	r, pub, hash, err := p.read()
	if err != nil {
		return nil, err
	}
	session, closeSession, err := p.session(pub, nil, inOut)
	if err != nil {
		return nil, err
	}
	defer closeSession()
	created, err := (tpm2.Create{
		ParentHandle: tpm2.AuthHandle{Handle: p.Handle, Name: r.Name, Auth: session},
		InSensitive: tpm2.TPM2BSensitiveCreate{Sensitive: &tpm2.TPMSSensitiveCreate{
			UserAuth: tpm2.TPM2BAuth{Buffer: canonicalAuth(auth)}, Data: tpm2.NewTPMUSensitiveCreate(&tpm2.TPM2BSensitiveData{Buffer: key}),
		}},
		InPublic: tpm2.New2B(tpm2.TPMTPublic{Type: tpm2.TPMAlgKeyedHash, NameAlg: tpm2.TPMAlgSHA256, ObjectAttributes: tpm2.TPMAObject{FixedTPM: true, FixedParent: true, UserWithAuth: true}}),
	}).Execute(p.TPM)
	if err != nil {
		return nil, err
	}
	childPub, err := created.OutPublic.Contents()
	if err != nil || !ValidSealed(*childPub) {
		return nil, ErrInvalid
	}
	protocol := Protocol
	if p.ECC {
		protocol = EccProtocol
	}
	return json.Marshal(Blob{Protocol: protocol, Namespace: p.Namespace, ParentHash: hash, Public: tpm2.Marshal(*childPub), Private: created.OutPrivate.Buffer})
}

// TPM authValue omits trailing zero octets. Apply the same representation
// to both the command authorization and the encrypted response session.
func canonicalAuth(auth []byte) []byte {
	return bytes.TrimRight(auth, "\x00")
}

func (p Parent) SealVerified(key, auth []byte) ([]byte, error) {
	data, err := p.Seal(key, auth)
	if err != nil {
		return nil, err
	}
	opened, err := p.Unseal(data, auth)
	defer Wipe(opened)
	if err != nil {
		return nil, err
	}
	if !bytes.Equal(opened, key) {
		return nil, ErrInvalid
	}
	blob, err := ParseBlob(data, p.Namespace)
	if err != nil {
		return nil, err
	}
	if !p.ECC {
		blob.Protocol = VerifiedProtocol
	}
	return json.Marshal(blob)
}

var ErrBinding = errors.New("sealed record belongs to a different TPM storage key")

// CheckBinding reads only the TPM public key and DA properties. It never uses
// the record's authorization or submits Load or Unseal.
func (p Parent) CheckBinding(data []byte) error {
	b, err := ParseBlob(data, p.Namespace)
	if err != nil {
		return err
	}
	if (b.Protocol == EccProtocol) != p.ECC {
		return ErrBinding
	}
	_, _, hash, err := p.read()
	if err != nil {
		return err
	}
	if hash != b.ParentHash {
		return ErrBinding
	}
	da, err := ReadDA(p.TPM)
	if err != nil {
		return err
	}
	// Leave two global attempts for other Windows clients. This does not change
	// DA settings or promise isolation from concurrent clients on the same TPM.
	if da.Maximum < 8 || da.RecoverySeconds == 0 || da.Counter >= da.Maximum-2 {
		return ErrBudget
	}
	return nil
}

func (p Parent) Unseal(data, auth []byte) ([]byte, error) {
	if len(auth) != 8 || auth[0] >= 16 {
		return nil, ErrInvalid
	}
	if err := p.CheckBinding(data); err != nil {
		return nil, err
	}
	b, err := ParseBlob(data, p.Namespace)
	if err != nil {
		return nil, err
	}
	r, pub, hash, err := p.read()
	if err != nil {
		return nil, err
	}
	if hash != b.ParentHash {
		return nil, ErrBinding
	}
	childPub, err := tpm2.Unmarshal[tpm2.TPMTPublic](b.Public)
	if err != nil {
		return nil, ErrInvalid
	}
	loadSession, closeLoad, err := p.session(pub, nil, inOut)
	if err != nil {
		return nil, err
	}
	defer closeLoad()
	loaded, err := (tpm2.Load{ParentHandle: tpm2.AuthHandle{Handle: p.Handle, Name: r.Name, Auth: loadSession}, InPrivate: tpm2.TPM2BPrivate{Buffer: b.Private}, InPublic: tpm2.New2B(*childPub)}).Execute(p.TPM)
	if err != nil {
		return nil, err
	}
	defer (tpm2.FlushContext{FlushHandle: loaded.ObjectHandle}).Execute(p.TPM)
	// Verify the loaded object's real TPM attributes, not just JSON input.
	actual, err := (tpm2.ReadPublic{ObjectHandle: loaded.ObjectHandle}).Execute(p.TPM)
	if err != nil {
		return nil, err
	}
	actualPub, err := actual.OutPublic.Contents()
	if err != nil || !ValidSealed(*actualPub) || !bytes.Equal(actual.Name.Buffer, loaded.Name.Buffer) || !bytes.Equal(tpm2.Marshal(*actualPub), b.Public) {
		return nil, ErrInvalid
	}
	session, closeSession, err := p.session(pub, canonicalAuth(auth), out)
	if err != nil {
		return nil, err
	}
	defer closeSession()
	// Exactly ONE Unseal. Never automatically retry rejected auth.
	result, err := (tpm2.Unseal{ItemHandle: tpm2.AuthHandle{Handle: loaded.ObjectHandle, Name: loaded.Name, Auth: session}}).Execute(p.TPM)
	if err != nil {
		return nil, err
	}
	if len(result.OutData.Buffer) != 32 {
		Wipe(result.OutData.Buffer)
		return nil, ErrInvalid
	}
	return result.OutData.Buffer, nil
}

func SafeError(err error) string {
	if errors.Is(err, ErrBinding) {
		return "TPM_RECORD_BINDING_MISMATCH"
	}
	if errors.Is(err, ErrBudget) {
		return "TPM_DA_BUDGET_UNAVAILABLE"
	}
	if errors.Is(err, ErrInvalid) {
		return "TPM_FORMAT_REJECTED"
	}
	if errors.Is(err, tpm2.TPMRCLockout) {
		return "TPM_LOCKED_OUT"
	}
	if errors.Is(err, tpm2.TPMRCAuthFail) || errors.Is(err, tpm2.TPMRCBadAuth) {
		return "TPM_AUTH_REJECTED"
	}
	return "TPM_OPERATION_FAILED"
}

func (p Parent) String() string { return fmt.Sprintf("TPM parent in namespace %s", p.Namespace) }
