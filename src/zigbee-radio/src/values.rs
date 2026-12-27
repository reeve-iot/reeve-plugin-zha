use zigbee_zcl::types::Class;
use zigbee_zcl::{DataType, Value};

pub fn number(value: &Value) -> Option<f64> {
    match value {
        Value::Bool(raw) => (*raw <= 1).then(|| f64::from(*raw)),
        Value::Bits(_, raw) => Some(*raw as f64),
        Value::Uint(kind, raw) => (*raw != largest(*kind)).then_some(*raw as f64),
        Value::Int(kind, raw) => (*raw != smallest(*kind)).then_some(*raw as f64),
        Value::Enum(DataType::Enum8, raw) => (*raw != 0xFF).then(|| f64::from(*raw)),
        Value::Enum(_, raw) => (*raw != 0xFFFF).then(|| f64::from(*raw)),
        Value::Float(_, raw) => raw.is_finite().then_some(*raw),
        _ => None,
    }
}

pub fn is_numeric(value: &Value) -> bool {
    matches!(
        value,
        Value::Bool(_)
            | Value::Bits(..)
            | Value::Uint(..)
            | Value::Int(..)
            | Value::Enum(..)
            | Value::Float(..)
    )
}

pub fn value(kind: DataType, number: f64) -> Result<Value, String> {
    let bits = 8 * kind.fixed_size().unwrap_or(0) as i32;
    let within = |low: f64, high: f64| {
        if number.fract() == 0.0 && (low..=high).contains(&number) {
            Ok(())
        } else {
            Err(format!("{number} does not fit {kind:?}"))
        }
    };
    let unsigned_limit = 2f64.powi(bits) - 1.0;
    match kind.class() {
        Class::Bool => within(0.0, 1.0).map(|()| Value::bool(number == 1.0)),
        Class::Bitmap | Class::Data => {
            within(0.0, unsigned_limit).map(|()| Value::Bits(kind, number as u64))
        }
        Class::Unsigned => within(0.0, unsigned_limit).map(|()| Value::Uint(kind, number as u64)),
        Class::Enum => within(0.0, unsigned_limit).map(|()| Value::Enum(kind, number as u16)),
        Class::Signed => within(-(2f64.powi(bits - 1)), 2f64.powi(bits - 1) - 1.0)
            .map(|()| Value::Int(kind, number as i64)),
        Class::Float => Ok(Value::Float(kind, number)),
        _ => Err(format!("{kind:?} is not a numeric type")),
    }
}

fn width(kind: DataType) -> u32 {
    8 * kind.fixed_size().unwrap_or(8) as u32
}

fn largest(kind: DataType) -> u64 {
    u64::MAX >> (64 - width(kind).clamp(8, 64))
}

fn smallest(kind: DataType) -> i64 {
    i64::MIN >> (64 - width(kind).clamp(8, 64))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_reading_the_device_marks_invalid_is_no_number() {
        assert_eq!(number(&Value::i16(-32768)), None);
        assert_eq!(number(&Value::u16(0xFFFF)), None);
        assert_eq!(
            number(&Value::Uint(DataType::Uint48, 0xFFFF_FFFF_FFFF)),
            None
        );
        assert_eq!(number(&Value::Int(DataType::Int24, -0x80_0000)), None);
        assert_eq!(number(&Value::Bool(0xFF)), None);
        assert_eq!(number(&Value::Float(DataType::Single, f64::NAN)), None);
    }

    #[test]
    fn a_reading_keeps_its_sign_and_size() {
        assert_eq!(number(&Value::i16(-1250)), Some(-1250.0));
        assert_eq!(number(&Value::Int(DataType::Int24, -5)), Some(-5.0));
        assert_eq!(
            number(&Value::Uint(DataType::Uint48, 123_456_789_012)),
            Some(123_456_789_012.0)
        );
    }

    #[test]
    fn a_number_that_does_not_fit_the_field_is_refused() {
        assert!(value(DataType::Uint8, 256.0).is_err());
        assert!(value(DataType::Uint8, -1.0).is_err());
        assert!(value(DataType::Uint8, 1.5).is_err());
        assert!(value(DataType::Int16, 40_000.0).is_err());
        assert_eq!(value(DataType::Int16, -500.0), Ok(Value::i16(-500)));
        assert!(value(DataType::CharString, 1.0).is_err());
    }
}
