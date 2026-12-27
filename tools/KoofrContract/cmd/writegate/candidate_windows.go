//go:build windows && writelab

package main

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/mail"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"syscall"
	"time"
	"unicode"
	"unsafe"

	"example.org/koofrcontract/internal/strict"
	"example.org/koofrcontract/internal/writeprobe"
)

const (
	candidateStore   = "OpenCfDrive.Koofr.NativeWriteLab"
	candidatePurpose = candidateStore + "/staged/v1"
	grantPurpose     = candidateStore + "/approval/v1"
)

var (
	candidateDenied = errors.New("candidate-refused")
	candidateRoot   = regexp.MustCompile("^/ocfd-lab-[a-f0-9]{32}$")
	excludedMount   = regexp.MustCompile("^[a-z0-9_-]{1,128}$")
	kernel32        = syscall.NewLazyDLL("kernel32.dll")
)

// Resolve additional DLLs from the OS system directory, never through the
// working directory, PATH or a caller-supplied SystemRoot.
func systemModule(name string) (*syscall.DLL, error) {
	var buf [260]uint16
	n, _, _ := kernel32.NewProc("GetSystemDirectoryW").Call(uintptr(unsafe.Pointer(&buf[0])), uintptr(len(buf)))
	if n == 0 || n >= uintptr(len(buf)) {
		return nil, candidateDenied
	}
	dir := syscall.UTF16ToString(buf[:n])
	if !filepath.IsAbs(dir) || len(filepath.VolumeName(dir)) != 2 {
		return nil, candidateDenied
	}
	return syscall.LoadDLL(filepath.Join(dir, name))
}

// Match .NET SpecialFolder.LocalApplicationData for the logged-in user.
// Do not follow environment variables or create missing directories.
func candidateDirectory() (string, error) {
	shell, err := systemModule("shell32.dll")
	if err != nil {
		return "", candidateDenied
	}
	defer shell.Release()
	fn, err := shell.FindProc("SHGetFolderPathW")
	if err != nil {
		return "", candidateDenied
	}
	var buf [260]uint16
	result, _, _ := fn.Call(0, 0x001c|0x4000, 0, 0, uintptr(unsafe.Pointer(&buf[0])))
	dir := syscall.UTF16ToString(buf[:])
	if result != 0 || !filepath.IsAbs(dir) || len(filepath.VolumeName(dir)) != 2 {
		return "", candidateDenied
	}
	return filepath.Join(dir, candidateStore), nil
}

type labBlob struct {
	size uint32
	data *byte
}

func protectLab(b []byte, purpose string, encrypt bool) ([]byte, error) {
	if len(b) == 0 || len(b) > 1<<20 {
		return nil, candidateDenied
	}
	lib, err := systemModule("crypt32.dll")
	if err != nil {
		return nil, candidateDenied
	}
	defer lib.Release()
	name := "CryptUnprotectData"
	if encrypt {
		name = "CryptProtectData"
	}
	fn, err := lib.FindProc(name)
	if err != nil {
		return nil, candidateDenied
	}
	salt := []byte(purpose)
	in := labBlob{uint32(len(b)), &b[0]}
	entropy := labBlob{uint32(len(salt)), &salt[0]}
	var out labBlob
	// Current user, CRYPTPROTECT_UI_FORBIDDEN, no prompts or descriptions.
	ok, _, _ := fn.Call(uintptr(unsafe.Pointer(&in)), 0, uintptr(unsafe.Pointer(&entropy)), 0, 0, 1, uintptr(unsafe.Pointer(&out)))
	runtime.KeepAlive(b)
	runtime.KeepAlive(salt)
	if ok == 0 || out.data == nil {
		return nil, candidateDenied
	}
	defer syscall.LocalFree(syscall.Handle(unsafe.Pointer(out.data)))
	data := unsafe.Slice(out.data, out.size)
	defer clear(data)
	if len(data) == 0 || len(data) > 1<<20 {
		return nil, candidateDenied
	}
	return append([]byte(nil), data...), nil
}

func seal(b []byte) ([]byte, error)   { return protectLab(b, grantPurpose, true) }
func unseal(b []byte) ([]byte, error) { return protectLab(b, grantPurpose, false) }

// Pin every component while reading. Reject links, redirected folders,
// alternate streams, device paths, cloud placeholders and hard links.
func readLabFile(name string, limit int64) ([]byte, error) {
	return openChecked(name, limit, nil)
}

// A bounded broker session can keep read-only handles to the already
// checked prefix. No write or delete sharing is granted on those files.
func openChecked(name string, limit int64, held *prefixLocks) ([]byte, error) {
	volume := filepath.VolumeName(name)
	if limit <= 0 || limit > 128<<20 || len(volume) != 2 || !filepath.IsAbs(name) ||
		filepath.Clean(name) != name || !filepath.IsLocal(name[3:]) || strings.ContainsAny(name[2:], ":/\x00") {
		return nil, candidateDenied
	}
	drive := volume + "\\"
	ptr, err := syscall.UTF16PtrFromString(drive)
	if err != nil {
		return nil, candidateDenied
	}
	kind, _, _ := kernel32.NewProc("GetDriveTypeW").Call(uintptr(unsafe.Pointer(ptr)))
	if kind != 3 {
		return nil, candidateDenied
	} // DRIVE_FIXED
	parts := strings.Split(name[3:], "\\")
	current := drive
	for i := -1; i < len(parts); i++ {
		if i >= 0 {
			if strings.TrimRight(parts[i], " .") != parts[i] {
				return nil, candidateDenied
			}
			current = filepath.Join(current, parts[i])
		}
		if held != nil && held.dirs[current] != nil {
			continue
		}
		ptr, err = syscall.UTF16PtrFromString(current)
		if err != nil {
			return nil, candidateDenied
		}
		parent := i < len(parts)-1
		access, share := uint32(syscall.GENERIC_READ), uint32(syscall.FILE_SHARE_READ)
		flags := uint32(syscall.FILE_FLAG_OPEN_REPARSE_POINT | 0x00100000) // OPEN_NO_RECALL
		if parent {
			access = 0x80
			share |= syscall.FILE_SHARE_WRITE
			flags |= syscall.FILE_FLAG_BACKUP_SEMANTICS
		}
		h, err := syscall.CreateFile(ptr, access, share, nil, syscall.OPEN_EXISTING, flags, 0)
		if err != nil {
			return nil, candidateDenied
		}
		file := os.NewFile(uintptr(h), "private")
		if file == nil {
			syscall.CloseHandle(h)
			return nil, candidateDenied
		}
		if held == nil {
			defer file.Close()
		} else {
			held.files = append(held.files, file)
		}
		var data syscall.ByHandleFileInformation
		t, err := syscall.GetFileType(h)
		if err != nil || t != syscall.FILE_TYPE_DISK || syscall.GetFileInformationByHandle(h, &data) != nil ||
			data.FileAttributes&(syscall.FILE_ATTRIBUTE_REPARSE_POINT|0x1000) != 0 ||
			(data.FileAttributes&syscall.FILE_ATTRIBUTE_DIRECTORY != 0) != parent {
			return nil, candidateDenied
		}
		if parent {
			if held != nil {
				held.dirs[current] = file
			}
			continue
		}
		if data.NumberOfLinks != 1 || data.FileSizeHigh != 0 || data.FileSizeLow == 0 || int64(data.FileSizeLow) > limit {
			return nil, candidateDenied
		}
		b, err := io.ReadAll(io.LimitReader(file, limit+1))
		if err != nil || len(b) != int(data.FileSizeLow) {
			return nil, candidateDenied
		}
		return b, nil
	}
	return nil, candidateDenied
}

type enrollmentPolicy struct {
	EmailHash string `json:"emailHash"`
	UserHash  string `json:"userHash"`
	Mount     string `json:"mount"`
	Build     string `json:"build"`
	Candidate string `json:"candidate"`
	Expires   int64  `json:"expires"`
	Approved  bool   `json:"approved"`
}

func enrollmentHash(h string) (d [32]byte, ok bool) {
	b, err := hex.DecodeString(h)
	if err != nil || len(b) != len(d) {
		return
	}
	copy(d[:], b)
	return d, d != [32]byte{}
}

func exactFields(b []byte, names ...string) bool {
	var fields map[string]json.RawMessage
	if !strict.UniqueJSON(b) || json.Unmarshal(b, &fields) != nil || len(fields) != len(names) {
		return false
	}
	for _, n := range names {
		if len(fields[n]) == 0 || string(fields[n]) == "null" {
			return false
		}
	}
	return true
}

func candidateAt(exe, dir string, now int64) (writeprobe.Config, error) {
	return scopedCandidate(exe, dir, now, 24)
}
func scopedCandidate(exe, dir string, now, hours int64) (writeprobe.Config, error) {
	var none writeprobe.Config
	policy, err := readLabFile(filepath.Join(filepath.Dir(exe), "policy.json"), 4096)
	var rule enrollmentPolicy
	if err != nil || !exactFields(policy, "emailHash", "userHash", "mount", "build", "candidate", "expires", "approved") ||
		json.Unmarshal(policy, &rule) != nil || !rule.Approved || rule.Expires <= now || hours < 1 || hours > 168 || rule.Expires > now+hours*3600 ||
		!excludedMount.MatchString(rule.Mount) {
		return none, candidateDenied
	}
	protectedEmail, ok1 := enrollmentHash(rule.EmailHash)
	protected, ok2 := enrollmentHash(rule.UserHash)
	image, ok3 := enrollmentHash(rule.Build)
	candidate, ok4 := enrollmentHash(rule.Candidate)
	if !ok1 || !ok2 || !ok3 || !ok4 {
		return none, candidateDenied
	}
	executable, err := readLabFile(exe, 128<<20)
	if err != nil || sha256.Sum256(executable) != image {
		return none, candidateDenied
	}
	encrypted, err := readLabFile(filepath.Join(dir, "pending.dpapi"), 16<<10)
	if err != nil || sha256.Sum256(encrypted) != candidate {
		return none, candidateDenied
	}
	payload, err := protectLab(encrypted, candidatePurpose, false)
	if err != nil {
		return none, candidateDenied
	}
	defer clear(payload)
	var c struct {
		Email, Secret, ProposedRoot string
		Authorized                  bool
	}
	if !exactFields(payload, "Email", "Secret", "ProposedRoot", "Authorized") || json.Unmarshal(payload, &c) != nil || c.Authorized ||
		!candidateRoot.MatchString(c.ProposedRoot) || len(c.Secret) < 8 || len(c.Secret) > 512 || strings.IndexFunc(c.Secret, unicode.IsControl) >= 0 ||
		strings.TrimSpace(c.Secret) == "" || len(c.Email) > 254 || strings.IndexFunc(c.Email, unicode.IsControl) >= 0 || strings.Contains(c.Email, ":") ||
		sha256.Sum256([]byte(strings.ToLower(c.Email))) == protectedEmail {
		return none, candidateDenied
	}
	addr, err := mail.ParseAddress(c.Email)
	if err != nil || addr.Address != c.Email {
		return none, candidateDenied
	}
	return writeprobe.Config{Email: c.Email, Password: c.Secret, Root: c.ProposedRoot, ProtectedAccount: protected, ProtectedMount: rule.Mount}, nil
}

func loadCandidate() (writeprobe.Config, string, error) {
	var none writeprobe.Config
	exe, err := os.Executable()
	if err != nil {
		return none, "", candidateDenied
	}
	dir, err := candidateDirectory()
	if err != nil {
		return none, "", candidateDenied
	}
	c, err := candidateAt(exe, dir, time.Now().Unix())
	if err != nil {
		return none, "", candidateDenied
	}
	return c, dir, nil
}
