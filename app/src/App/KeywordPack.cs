using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 잠근 키워드 자료 (keywords.pack): 한 사장님의 키워드 정리 엑셀을 암호로 잠가 업데이트에 같이 넣음
    //  - 코드를 입력한 PC에서만 풀려 그 PC의 검색어 사전에 들어감. 코드가 없는 PC에서는 아무 일도 안 함
    //  - 코드는 저장소·업데이트 파일에 넣지 않음 (그 사장님께 따로 전달). 코드를 한 번 넣으면 다음 업데이트의 새 자료는 저절로 들어감
    //  - 모양: "SKP1" + salt 16 + iv 16 + AES-256-CBC 암호문 + HMAC-SHA256 32
    public static class KeywordPack
    {
        public class State { public string Code; public string Applied; }
        public const string SourceName = "잠근 키워드 자료";
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("SKP1");
        public static string PackPath { get { return Path.Combine(Store.Dir, "keywords.pack"); } }
        static string StatePath { get { return Path.Combine(Store.Dir, "keywords_pack_state.json"); } }

        public static string CleanCode(string s) { return Regex.Replace((s ?? "").ToUpperInvariant(), "[^A-Z0-9]", ""); }

        static void Keys(string code, byte[] salt, out byte[] enc, out byte[] mac)
        {
            using (var k = new Rfc2898DeriveBytes(CleanCode(code), salt, 50000)) { enc = k.GetBytes(32); mac = k.GetBytes(32); }
        }

        public static byte[] Seal(byte[] plain, string code)
        {
            if (CleanCode(code).Length < 20) throw new ArgumentException("코드가 너무 짧습니다.");
            byte[] salt = new byte[16], iv = new byte[16], enc, mac;
            using (var r = RandomNumberGenerator.Create()) { r.GetBytes(salt); r.GetBytes(iv); }
            Keys(code, salt, out enc, out mac);
            byte[] ct;
            using (var aes = new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (var t = aes.CreateEncryptor(enc, iv)) ct = t.TransformFinalBlock(plain, 0, plain.Length);
            byte[] body = Magic.Concat(salt).Concat(iv).Concat(ct).ToArray();
            using (var h = new HMACSHA256(mac)) return body.Concat(h.ComputeHash(body)).ToArray();
        }

        // 코드가 틀리거나 파일이 바뀌었으면 null
        public static byte[] Open(byte[] pack, string code)
        {
            if (pack == null || pack.Length < 4 + 16 + 16 + 16 + 32 || !pack.Take(4).SequenceEqual(Magic)) return null;
            byte[] salt = pack.Skip(4).Take(16).ToArray(), iv = pack.Skip(20).Take(16).ToArray(), body = pack.Take(pack.Length - 32).ToArray(), sig = pack.Skip(pack.Length - 32).ToArray(), enc, mac;
            Keys(code, salt, out enc, out mac);
            using (var h = new HMACSHA256(mac))
            {
                byte[] want = h.ComputeHash(body); int diff = 0;
                for (int i = 0; i < 32; i++) diff |= want[i] ^ sig[i];
                if (diff != 0) return null;
            }
            using (var aes = new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (var t = aes.CreateDecryptor(enc, iv)) return t.TransformFinalBlock(body, 36, body.Length - 36);
        }

        static string Hash(byte[] b) { using (var h = SHA256.Create()) return Convert.ToBase64String(h.ComputeHash(b)); }

        // 코드 입력. 맞으면 자료를 넣고 결과 문구를 돌려줌
        public static string Enter(string code)
        {
            if (CleanCode(code).Length == 0) throw new Exception("코드가 비어 있습니다.");
            if (!File.Exists(PackPath)) throw new Exception("이 버전에는 잠근 키워드 자료가 없습니다. 먼저 최신 버전으로 업데이트해 주세요.");
            return Apply(CleanCode(code), File.ReadAllBytes(PackPath));
        }

        // 켤 때: 코드를 넣어 둔 PC이고 새 자료가 왔으면 저절로 넣음. 할 일이 없으면 null
        public static string ApplyIfNew()
        {
            if (!File.Exists(StatePath) || !File.Exists(PackPath)) return null;
            var st = Store.Load<State>(StatePath);
            if (st == null || string.IsNullOrEmpty(st.Code)) return null;
            byte[] pack = File.ReadAllBytes(PackPath);
            if (st.Applied == Hash(pack)) return null;
            return Apply(st.Code, pack);
        }

        static string Apply(string code, byte[] pack)
        {
            byte[] xlsx = Open(pack, code);
            if (xlsx == null) throw new Exception("코드가 맞지 않습니다. 받은 코드를 그대로 붙여넣어 주세요.");
            string msg;
            using (var ms = new MemoryStream(xlsx)) msg = SalesBookImport.Import(SourceName, ms);
            Store.Save(StatePath, new State { Code = code, Applied = Hash(pack) });
            return msg;
        }
    }
}
