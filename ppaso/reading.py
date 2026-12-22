"""Ppaso가 숫자를 정수로 바꾸고 기호를 제거하기 전에 읽기를 지정한다."""
from datetime import date
import re

_HOURS = ("", "한", "두", "세", "네", "다섯", "여섯", "일곱", "여덟", "아홉", "열", "열한", "열두")
_DIGITS = "영일이삼사오육칠팔구"
# 시점, 시험 등은 시각으로 간주하지 않는다. 13시 이상은 한자어 읽기를 유지한다.
_HOUR = re.compile(r"(?<![0-9.])(0?[1-9]|1[0-2])[ \t]*시(?=$|[^가-힣]|부터|까지|에|경|쯤|로|가|를|입니다|이후|이전|간|정각|반|와|는)")
_NUMBER = re.compile(r"(?<![0-9.])0[0-9]+(?=[ \t]*(?:번(?!째)|구역|호기))")
_DATE = re.compile(r"(?<![A-Za-z0-9.])([0-9]{4})([-./])([0-9]{1,2})\2([0-9]{1,2})(?![0-9]|[./-][0-9])")
_CLOCK = re.compile(r"(?<![A-Za-z0-9.])(?<![0-9]:)([01]?[0-9]|2[0-3]):([0-5][0-9])(?![0-9A-Za-z]|:[0-9])")
_TIME = (r"(?:(?:오전|오후)[ \t]*)?(?:[01]?[0-9]|2[0-3])"
         r"(?::[0-5][0-9]|[ \t]*시(?:[ \t]*(?:[0-5]?[0-9]분|반|정각))?)")
_TIME_RANGE = re.compile(
    rf"(?<![A-Za-z0-9.])(?<![0-9]:)({_TIME})[ \t]*[~～][ \t]*({_TIME})(?=$|[^가-힣A-Za-z0-9:]|까지|입니다)"
)
_LOCATION_RANGE = re.compile(
    r"(?<![A-Za-z0-9.])((?:지하[ \t]*)?[0-9]+[ \t]*층)[ \t]*[~～][ \t]*"
    r"((?:지하[ \t]*)?[0-9]+[ \t]*층)(?!계|[A-Za-z0-9])"
)
_ID_RANGE = re.compile(
    r"(?<![A-Za-z0-9.])([0-9]+)[ \t]*(?:(구역|호기|번)[ \t]*)?[~～][ \t]*"
    r"([0-9]+)[ \t]*(구역|호기|번(?!째))(?![A-Za-z0-9])"
)
_ZONE_RANGE = re.compile(
    r"(?<![A-Za-z0-9.-])([A-Z][0-9]+[ \t]*구역)[ \t]*[~～][ \t]*"
    r"([A-Z][0-9]+[ \t]*구역)(?![A-Za-z0-9])"
)
# Keep ordinary quantities, queue numbers and extensions as numbers.
_EMERGENCY = re.compile(
    r"(?<![A-Za-z0-9.-])(119|112)"
    r"(?=(?:번)?(?:으로|로|에)?[ \t]*(?:(?:즉시|바로)[ \t]*)?(?:신고(?!서)|전화|연락|안전센터|구조대|구급대|상황실))"
)
_REPORT_NUMBER = re.compile(r"((?:긴급[ \t]*신고|신고[ \t]*번호)[ \t]*[:：]?[ \t]*)(119|112)(?=$|[ \t,!?]|[.](?![0-9])|입니다)")
_PHONE = re.compile(r"(?<![A-Za-z0-9-])(02|01[016789]|03[1-3]|04[1-4]|05[1-5]|06[1-4]|070)-([0-9]{3,4})-([0-9]{4})(?![A-Za-z0-9-])")
_PRICE = re.compile(r"(?<![0-9A-Za-z.,])([0-9]{1,3}(?:,[0-9]{3})+)[ \t]*원")
_PLATE = re.compile(r"(?<![A-Za-z0-9.])([0-9]{2,3})([가나다라마거너더러머버서어저고노도로모보소오조구누두루무부수우주바사아자허하호배])([0-9]{4})(?![A-Za-z0-9년호동])")
_CODE = re.compile(r"(?<![A-Za-z0-9])([A-Z])-?(0[0-9]+)(?![A-Za-z0-9]|[.][0-9])")
_NO = re.compile(r"(?<![A-Za-z0-9])No\.[ \t]*([0-9]+)(?![A-Za-z0-9]|[.][0-9])(?:[ \t]*번)?")
_FLOOR = re.compile(r"(?<![A-Za-z0-9.])(B?)([1-9][0-9]?)F(?![A-Za-z0-9-]|[.][0-9])(?:[ \t]*층)?")
_MONTH = re.compile(r"(?<![0-9A-Za-z.])(0?6|10)월(?!요일|[A-Za-z])")
_SERVICE = re.compile(r"(?<![A-Za-z0-9-])(1[568][0-9]{2})-([0-9]{4})(?![A-Za-z0-9-])")
_AMOUNT = r"(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)"
_DECIMAL = r"[-−]?[0-9]+(?:\.[0-9]+)?"
_MONEY_RANGE = re.compile(rf"(?<![0-9A-Za-z.,−-])({_AMOUNT})[ \t]*[~～][ \t]*({_AMOUNT})[ \t]*(원)(?!인|[A-Za-z])")
_METRIC_RANGE = re.compile(
    rf"(?<![0-9A-Za-z.,−-])({_DECIMAL})[ \t]*[~～][ \t]*({_DECIMAL})"
    r"[ \t]*(kg|g|km|cm|mm|m(?![²³])|%|％|℃|°C|℉|°F|도(?!로|시))(?![A-Za-z0-9])"
)
_RANGE = re.compile(
    r"(?<![0-9A-Za-z.,−-])([0-9]+)[ \t]*[~～][ \t]*([0-9]+)[ \t]*"
    r"(분(?!야|류)|초(?!등)|일(?!정)|층(?!계)|시간|시(?=$|[^가-힣]|부터|까지|에|입니다))(?![A-Za-z])"
)
_METRIC = {"kg": "킬로그램", "g": "그램", "km": "킬로미터", "cm": "센티미터", "mm": "밀리미터", "m": "미터"}
_MEASURE = re.compile(
    r"(?<![0-9A-Za-z.])(?P<sign>[-−]?)(?P<whole>[0-9]+)(?:\.(?P<fraction>[0-9]+))?"
    r"[ \t]*(?P<unit>%|％|도|℃|°C|℉|°F|kg|g|km|cm|mm|m(?![²³]))(?![A-Za-z0-9])"
)


def _digits(value):
    return "".join("공" if d == "0" else _DIGITS[int(d)] for d in value)


def _date(match):
    try:
        day = date(int(match[1]), int(match[3]), int(match[4]))
    except ValueError:
        return match[0]
    return f"{day.year}년 {day.month}월 {day.day}일"


def _clock(match):
    hour, minute = map(int, match.groups())
    spoken = _HOURS[hour] if 1 <= hour <= 12 else str(hour)
    return spoken + " 시" + (f" {minute} 분" if minute else "")


def _floor(match):
    if match[1]:
        if match.string[max(0, match.start() - 16):match.start()].rstrip().endswith(("비타민", "등급", "모델", "제품명")):
            return match[0]
        if match.string[:match.start()].rstrip().endswith("지하"):
            return f"{match[2]}층"
        return f"지하 {match[2]}층"
    return f"{match[2]}층"


def _price(match):
    # 원본 정규화기가 처리할 수 있는 최대 단위는 조다.
    amount = match[1].replace(",", "")
    return amount + " 원" if len(amount) <= 16 else match[0]


def _measure(match):
    # 정수부는 원본 정규화기에 맡기고 소수부는 0을 포함해 한 자리씩 읽는다.
    value = ("마이너스 " if match["sign"] else "") + match["whole"]
    unit = match["unit"]
    if match["fraction"]:
        value += (" 점 " if unit in _METRIC else "점 ") + "".join(_DIGITS[int(d)] for d in match["fraction"])
    if unit in _METRIC:
        return value + " " + _METRIC[unit]
    if unit in ("℉", "°F"):
        return "화씨 " + value + "도"
    return value + (" 퍼센트" if unit in ("%", "％") else "도")


def prepare(text):
    text = _DATE.sub(_date, text)
    text = _MONTH.sub(lambda m: "시월" if m[1] == "10" else "유월", text)
    # Preserve the range before the model strips punctuation.
    text = _TIME_RANGE.sub(lambda m: f"{m[1]}부터 {m[2]}" +
                           ("" if m.string[m.end():].lstrip().startswith("까지") else "까지"), text)
    text = _CLOCK.sub(_clock, text)
    text = _EMERGENCY.sub(lambda m: _digits(m[1]), text)
    text = _REPORT_NUMBER.sub(lambda m: m[1] + _digits(m[2]), text)
    text = _PHONE.sub(lambda m: " ".join(map(_digits, m.groups())), text)
    text = _SERVICE.sub(lambda m: " ".join(map(_digits, m.groups())), text)
    # Expand complete endpoints before processing the final amount, hour or unit.
    for pattern in (_MONEY_RANGE, _METRIC_RANGE, _RANGE):
        text = pattern.sub(r"\1 \3에서 \2 \3", text)
    text = _PRICE.sub(_price, text)
    text = _PLATE.sub(lambda m: f"{_digits(m[1])} {m[2]} {_digits(m[3])}", text)
    text = _ZONE_RANGE.sub(r"\1에서 \2", text)
    text = _CODE.sub(lambda m: m[1] + " " + _digits(m[2]), text)
    text = _NO.sub(r"\1번", text)
    text = _FLOOR.sub(_floor, text)
    text = _LOCATION_RANGE.sub(r"\1에서 \2", text)
    text = _ID_RANGE.sub(lambda m: m[0] if m[2] and m[2] != m[4]
                         else f"{m[1]}{m[4]}에서 {m[3]}{m[4]}", text)
    text = _HOUR.sub(lambda m: _HOURS[int(m[1])] + " 시", text)
    text = _NUMBER.sub(lambda m: _digits(m[0]), text)
    return _MEASURE.sub(_measure, text)
